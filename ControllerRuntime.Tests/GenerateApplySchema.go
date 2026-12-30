//go:build ignore

// Regenerate from ref/controller-runtime using the versions pinned in go.mod.
// go run -mod=readonly ../../ControllerRuntime.Tests/GenerateApplySchema.go > ../../ControllerRuntime/Client/BuiltInApplySchema.g.cs
package main

import (
	"encoding/json"
	"fmt"
	"maps"
	"os"
	"os/exec"
	"reflect"
	"slices"
	"strings"

	"k8s.io/api/imagepolicy/v1alpha1"
	"k8s.io/client-go/kubernetes/scheme"
	"sigs.k8s.io/structured-merge-diff/v7/typed"
)

var models = map[string]reflect.Type{}

func modelName(t reflect.Type) string {
	return "io.k8s." + strings.ReplaceAll(strings.TrimPrefix(t.PkgPath(), "k8s.io/"), "/", ".") + "." + t.Name()
}

func collect(t reflect.Type) {
	switch t.Kind() {
	case reflect.Map, reflect.Pointer, reflect.Slice:
		collect(t.Elem())
	case reflect.Struct:
		if !strings.HasPrefix(t.PkgPath(), "k8s.io/") {
			return
		}
		name := modelName(t)
		if models[name] != nil {
			return
		}
		models[name] = t
		for f := range t.Fields() {
			if f.IsExported() {
				collect(f.Type)
			}
		}
	}
}

func must[T any](v T, err error) T {
	if err != nil {
		panic(err)
	}
	return v
}

// Marshal real Go zero values so embedded fields, omitempty and custom codecs
// are handled by the same rules as the fake client's typed conversion.
func zero(t reflect.Type) string {
	return string(must(json.Marshal(reflect.Zero(t).Interface())))
}

func fields(t reflect.Type) map[string]json.RawMessage {
	var m map[string]json.RawMessage
	if err := json.Unmarshal([]byte(zero(t)), &m); err != nil {
		panic(err)
	}
	return m
}

func short(name string) string {
	return strings.TrimPrefix(strings.TrimPrefix(name, "io.k8s.api."), "io.k8s.apimachinery.pkg.")
}

// Only anonymous fields with no JSON name promote their members. In
// particular, ObjectMeta is embedded but lives under "metadata".
func jsonFields(t reflect.Type) map[string]reflect.Type {
	result := map[string]reflect.Type{}
	for f := range t.Fields() {
		name, _, _ := strings.Cut(f.Tag.Get("json"), ",")
		if !f.IsExported() || name == "-" {
			continue
		}
		if name == "" && f.Anonymous {
			maps.Copy(result, jsonFields(f.Type))
		} else if name != "" {
			result[name] = f.Type
		}
	}
	return result
}

// A nil pointer and a pointer to false both have the same scalar schema.
// Probe the enclosing struct to distinguish them, and to account for
// omitempty, omitzero and custom MarshalJSON methods.
func omitEmpty(parent reflect.Type, name string, ft reflect.Type) string {
	var probe, kind string
	if ft.Kind() == reflect.Pointer {
		ft = ft.Elem()
	}
	switch ft.Kind() {
	case reflect.Struct:
		if short(modelName(ft)) != "apis.meta.v1.Time" {
			return ""
		}
		probe, kind = `"0001-01-01T00:00:00Z"`, "Time"
	case reflect.String:
		probe, kind = `""`, "String"
	case reflect.Bool:
		probe, kind = "false", "Boolean"
	case reflect.Int, reflect.Int32, reflect.Int64, reflect.Uint, reflect.Uint32, reflect.Uint64, reflect.Float32, reflect.Float64:
		probe, kind = "0", "Number"
	case reflect.Map:
		probe, kind = "{}", "Map"
	case reflect.Slice:
		probe, kind = "[]", "List"
		if ft.Elem().Kind() == reflect.Uint8 {
			probe, kind = `""`, "String"
		}
	default:
		return ""
	}
	v := reflect.New(parent).Interface()
	if err := json.Unmarshal([]byte(fmt.Sprintf(`{%q:%s}`, name, probe)), v); err != nil {
		panic(err)
	}
	var result map[string]json.RawMessage
	if err := json.Unmarshal(must(json.Marshal(v)), &result); err != nil {
		panic(err)
	}
	if _, present := result[name]; present {
		return ""
	}
	return kind
}

// The conversion type is independent of SMD's structural schema. In
// particular, Quantity and IntOrString both use custom JSON codecs.
func wireKind(t reflect.Type) string {
	switch t.Kind() {
	case reflect.Struct:
		switch short(modelName(t)) {
		case "api.resource.Quantity", "util.intstr.IntOrString", "apis.meta.v1.Time", "apis.meta.v1.MicroTime", "apis.meta.v1.Duration":
			return t.Name()
		case "runtime.RawExtension", "apis.meta.v1.FieldsV1":
			return "Raw"
		}
		return "Object"
	case reflect.Slice:
		switch t.Elem().Kind() {
		case reflect.Uint8:
			return "Bytes"
		case reflect.String:
			return "Strings"
		}
	case reflect.Int, reflect.Uint:
		if t.Kind() == reflect.Int {
			return "Int64"
		}
		return "Uint64"
	case reflect.String, reflect.Bool, reflect.Int8, reflect.Int16, reflect.Int32, reflect.Int64,
		reflect.Uint8, reflect.Uint16, reflect.Uint32, reflect.Uint64, reflect.Float32, reflect.Float64:
		k := t.Kind().String()
		return strings.ToUpper(k[:1]) + k[1:]
	}
	panic("unsupported wire type: " + t.String())
}

func fieldArgs(parent reflect.Type, name string, ft reflect.Type, value json.RawMessage) string {
	var args []string
	if value != nil {
		args = append(args, fmt.Sprintf("Zero: %q", value))
	} else if kind := omitEmpty(parent, name, ft); kind != "" {
		args = append(args, "Omit: EmptyValue."+kind)
	}
	if ft.Kind() == reflect.Pointer {
		ft = ft.Elem()
	}
	if ft.Kind() == reflect.Map || ft.Kind() == reflect.Slice && ft.Elem().Kind() != reflect.Uint8 {
		if ft.Kind() == reflect.Map {
			args = append(args, "Map: true")
		}
		ft = ft.Elem()
		args = append(args, fmt.Sprintf("ElementZero: %q", zero(ft)))
	}
	args = append(args, "Kind: WireKind."+wireKind(ft))
	if ft.Kind() == reflect.Struct {
		args = append(args, fmt.Sprintf("Model: %q", short(modelName(ft))))
	}
	return strings.Join(args, ", ")
}

func main() {
	defaultTypes := maps.Clone(scheme.Scheme.AllKnownTypes())
	// ImageReview is not part of client-go's default scheme.
	if err := v1alpha1.AddToScheme(scheme.Scheme); err != nil {
		panic(err)
	}
	dir := strings.TrimSpace(string(must(exec.Command("go", "list", "-m", "-f", "{{.Dir}}", "k8s.io/client-go").Output())))
	raw := must(os.ReadFile(dir + "/applyconfigurations/internal/internal.go"))
	_, literal, ok := strings.Cut(string(raw), "var schemaYAML = typed.YAMLObject(\x60")
	if !ok {
		panic("missing client-go apply schema")
	}
	body, _, _ := strings.Cut(literal, "\x60")
	p := must(typed.NewParser(typed.YAMLObject(body)))
	var roots []string

	for gvk, t := range scheme.Scheme.AllKnownTypes() {
		if !strings.HasPrefix(t.PkgPath(), "k8s.io/api/") || strings.HasSuffix(gvk.Kind, "List") {
			continue
		}
		collect(t)
		name := must(scheme.Scheme.ToOpenAPIDefinitionName(gvk))
		model := fmt.Sprintf("null, ConversionModel: %q", short(name))
		if _, ok := p.Schema.FindNamedType(name); ok {
			model = fmt.Sprintf("%q", short(name))
		}
		if defaultTypes[gvk] == nil {
			model += ", DefaultTyped: false"
		}
		obj := fields(t)
		delete(obj, "metadata")
		roots = append(roots, fmt.Sprintf("        (%q, %q, %q) => new(%s, Zero: %q),", gvk.Group, gvk.Version, gvk.Kind, model, must(json.Marshal(obj))))
	}
	slices.Sort(roots)
	fmt.Println(`// <auto-generated />
// ControllerRuntime.Tests/GenerateApplySchema.go, Kubernetes v0.38.0, structured-merge-diff v7.0.1.
using KubeMachinery.Schema;

namespace ControllerRuntime.Client;

internal readonly partial record struct BuiltInApplySchema
{
    internal static BuiltInApplySchema Root(GroupVersionKind gvk) => (gvk.Group, gvk.Version, gvk.Kind) switch
    {`)
	fmt.Println(strings.Join(roots, "\n"))
	fmt.Println(`        _ => default
    };

    private static readonly Dictionary<string, Dictionary<string, BuiltInApplySchema>> Fields = new()
    {`)
	for _, name := range slices.Sorted(maps.Keys(models)) {
		t := models[name]
		if reflect.PointerTo(t).Implements(reflect.TypeFor[json.Marshaler]()) {
			continue
		}
		obj := fields(t)
		modelFields := jsonFields(t)
		if def, ok := p.Schema.FindNamedType(name); ok && def.Map != nil {
			for _, f := range def.Map.Fields {
				if modelFields[f.Name] == nil {
					panic(name + "." + f.Name)
				}
			}
		}
		fmt.Printf("        [%q] = new()\n        {\n", short(name))
		for _, field := range slices.Sorted(maps.Keys(modelFields)) {
			args := fieldArgs(t, field, modelFields[field], obj[field])
			fmt.Printf("            [%q] = new(%s),\n", field, args)
		}
		fmt.Println("        },")
	}
	fmt.Println("    };\n}")
}
