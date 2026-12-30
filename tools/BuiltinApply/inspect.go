// Export the pinned Go scheme, wire types and client-go apply graph for the
// build-time generator. No Go source or reflection is needed at runtime.
package main

import (
	"encoding/json"
	"go/ast"
	"go/parser"
	"go/token"
	"os"
	"path/filepath"
	"reflect"
	"regexp"
	"strings"

	admission "k8s.io/api/admission/v1"
	admissionbeta "k8s.io/api/admission/v1beta1"
	discovery "k8s.io/api/apidiscovery/v2"
	image "k8s.io/api/imagepolicy/v1alpha1"
	ext "k8s.io/apiextensions-api/pkg/apis/apiextensions/v1"
	beta "k8s.io/apiextensions-api/pkg/apis/apiextensions/v1beta1"
	extensions "k8s.io/apiextensions-api/pkg/client/applyconfiguration"
	"k8s.io/apimachinery/pkg/api/meta"
	metav1 "k8s.io/apimachinery/pkg/apis/meta/v1"
	metabeta "k8s.io/apimachinery/pkg/apis/meta/v1beta1"
	"k8s.io/apimachinery/pkg/runtime"
	"k8s.io/apimachinery/pkg/runtime/schema"
	apply "k8s.io/client-go/applyconfigurations"
	"k8s.io/client-go/kubernetes/scheme"
)

type field struct{ Wire, Type, Mode string }
type entry struct {
	Group, Version, Kind, Model, Plural, Apply, Schema string
	Resource, Cluster, Status, Scale, Unversioned      bool
}

var graph = map[string][]field{}

func key(t reflect.Type) string {
	path := strings.Split(t.PkgPath(), "/")
	return strings.Join(path[len(path)-2:], "/") + "/" + t.Name()
}

func visit(t reflect.Type) string {
	k := key(t)
	if _, ok := graph[k]; !ok {
		graph[k] = []field{}
		fields(k, t)
	}
	return k
}

func wireType(t reflect.Type) string {
	if t.Kind() == reflect.Pointer {
		return wireType(t.Elem())
	}
	switch t.Kind() {
	case reflect.Map:
		return "map:" + wireType(t.Elem())
	case reflect.Slice:
		return "list:" + wireType(t.Elem())
	case reflect.Struct:
		switch t.String() {
		case "v1.Time", "v1.MicroTime", "resource.Quantity", "intstr.IntOrString", "runtime.RawExtension", "v1.FieldsV1":
			return t.String()
		}
		if strings.HasPrefix(t.Name(), "JSONSchemaPropsOr") || t.Name() == "JSON" {
			return "json"
		}
		return visit(t)
	case reflect.Interface:
		return "json"
	default:
		return t.Kind().String()
	}
}

func fields(k string, t reflect.Type) {
	for i := 0; i < t.NumField(); i++ {
		p := t.Field(i)
		wire, _, _ := strings.Cut(p.Tag.Get("json"), ",")
		v := p.Type
		if !p.IsExported() || wire == "-" {
			continue
		}
		if wire == "" {
			if v.Kind() == reflect.Pointer {
				v = v.Elem()
			}
			if p.Anonymous && v.Name() != "TypeMetaApplyConfiguration" {
				fields(k, v)
			}
			continue
		}
		if !strings.HasSuffix(t.Name(), "ApplyConfiguration") {
			graph[k] = append(graph[k], field{wire, wireType(v), "wire"})
			continue
		}
		mode := "set"
		switch v.Kind() {
		case reflect.Pointer:
			v = v.Elem()
		case reflect.Map:
			mode = "merge"
			v = v.Elem()
		case reflect.Slice:
			mode = "append"
			v = v.Elem()
		}
		name := wireType(v)
		if v.Name() == "ResourceList" || strings.HasPrefix(v.Name(), "JSONSchema") && v.Kind() == reflect.Map || v.Name() == "ValidationRules" || v.Name() == "ExtraValue" {
			name = "v1." + v.Name()
		}
		graph[k] = append(graph[k], field{wire, name, mode})
	}
}

var modules = os.Args[1]
var cluster = map[string]bool{}

func readScopes(root string) {
	files, err := filepath.Glob(root + "/*/*/types*.go")
	if err != nil {
		panic(err)
	}
	for _, path := range files {
		file, err := parser.ParseFile(token.NewFileSet(), path, nil, parser.ParseComments)
		if err != nil {
			panic(err)
		}
		var last token.Pos
		for _, decl := range file.Decls {
			d, ok := decl.(*ast.GenDecl)
			if !ok || d.Tok != token.TYPE {
				continue
			}
			marked := false
			for _, c := range file.Comments {
				if c.Pos() > last && c.End() < d.Pos() {
					marked = marked || strings.Contains(c.Text(), "+genclient:nonNamespaced")
				}
			}
			last = d.End()
			if !marked {
				continue
			}
			for _, spec := range d.Specs {
				if t, ok := spec.(*ast.TypeSpec); ok {
					cluster[filepath.ToSlash(filepath.Dir(strings.TrimPrefix(path, root+"/")))+"/"+t.Name.Name] = true
				}
			}
		}
	}
}

var typePattern = regexp.MustCompile(`Parser\(\).Type\("([^"]+)"\)`)

func main() {
	readScopes(modules + "/api@v0.38.0")
	s := runtime.NewScheme()
	metav1.AddToGroupVersion(s, metav1.Unversioned)
	for _, add := range []func(*runtime.Scheme) error{
		scheme.AddToScheme, ext.AddToScheme, beta.AddToScheme,
		admission.AddToScheme, admissionbeta.AddToScheme, discovery.AddToScheme, image.AddToScheme,
		metav1.AddMetaToScheme, metabeta.AddMetaToScheme,
	} {
		if err := add(s); err != nil {
			panic(err)
		}
	}
	metav1.AddToGroupVersion(s, metav1.SchemeGroupVersion)
	s.AddKnownTypes(metav1.SchemeGroupVersion, &metav1.Status{})
	metav1.AddToGroupVersion(s, schema.GroupVersion{Group: "apiregistration.k8s.io", Version: "v1"})
	var entries []entry
	priorities := map[string][]string{}
	for gvk, t := range s.AllKnownTypes() {
		if gvk.Version == runtime.APIVersionInternal {
			continue
		}
		if _, ok := priorities[gvk.Group]; !ok {
			for _, gv := range s.PrioritizedVersionsForGroup(gvk.Group) {
				priorities[gvk.Group] = append(priorities[gvk.Group], gv.Version)
			}
		}
		plural, _ := meta.UnsafeGuessKindToResource(gvk)
		obj := reflect.New(t).Interface().(runtime.Object)
		unversioned, _ := s.IsUnversioned(obj)
		_, hasMeta := t.FieldByName("ObjectMeta")
		e := entry{Group: gvk.Group, Version: gvk.Version, Kind: gvk.Kind, Model: visit(t), Plural: plural.Resource,
			Resource:    hasMeta && gvk.Kind != "RangeAllocation" && gvk.Kind != "PartialObjectMetadata",
			Cluster:     cluster[key(t)] || gvk.Kind == "CustomResourceDefinition" || gvk.Kind == "APIGroupDiscovery",
			Unversioned: unversioned && gvk.GroupVersion() == metav1.Unversioned}
		a := apply.ForKind(gvk)
		if a == nil {
			a = extensions.ForKind(gvk)
		}
		if a != nil && (e.Resource || gvk == metav1.SchemeGroupVersion.WithKind("DeleteOptions")) {
			at := reflect.TypeOf(a).Elem()
			e.Apply = visit(at)
			path := strings.TrimPrefix(at.PkgPath(), "k8s.io/")
			mod, sub, _ := strings.Cut(path, "/")
			src, err := os.ReadFile(filepath.Join(modules, mod+"@v0.38.0", sub, strings.ToLower(t.Name())+".go"))
			if err != nil {
				panic(err)
			}
			if m := typePattern.FindStringSubmatch(string(src)); m != nil {
				e.Schema = m[1]
			}
			if e.Schema != "" {
				namespaced := strings.Contains(string(src), "func "+t.Name()+"(name, namespace string)")
				if namespaced == e.Cluster {
					panic("inconsistent client scope for " + e.Model)
				}
			}
			e.Scale = strings.Contains(string(src), "func Extract"+t.Name()+"Scale(")
			e.Status = strings.Contains(string(src), "func Extract"+t.Name()+"Status(")
		}
		entries = append(entries, e)
	}
	if err := json.NewEncoder(os.Stdout).Encode(struct {
		Entries    []entry
		Graph      map[string][]field
		Priorities map[string][]string
	}{entries, graph, priorities}); err != nil {
		panic(err)
	}
}
