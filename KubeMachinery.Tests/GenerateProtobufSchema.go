//go:build ignore

// Regenerate from ref/controller-runtime using the Kubernetes v0.38.0 modules pinned in go.mod
// and protoc (e.g. `mise x protoc@36.2 -- protoc`):
//
//	cd /path/to/ref/controller-runtime
//	go run /path/to/KubeMachinery.Tests/GenerateProtobufSchema.go > /path/to/KubeMachinery/Serialization/Protobuf/KubeProtobufSchema.g.cs
package main

import (
	"bytes"
	"fmt"
	"io/fs"
	"maps"
	"os"
	"os/exec"
	"path/filepath"
	"reflect"
	"slices"
	"strconv"
	"strings"

	"google.golang.org/protobuf/proto"
	"google.golang.org/protobuf/types/descriptorpb"

	admissionv1 "k8s.io/api/admission/v1"
	admissionv1beta1 "k8s.io/api/admission/v1beta1"
	apidiscoveryv2 "k8s.io/api/apidiscovery/v2"
	imagepolicyv1alpha1 "k8s.io/api/imagepolicy/v1alpha1"
	apiextv1 "k8s.io/apiextensions-api/pkg/apis/apiextensions/v1"
	apiextv1beta1 "k8s.io/apiextensions-api/pkg/apis/apiextensions/v1beta1"
	metav1 "k8s.io/apimachinery/pkg/apis/meta/v1"
	metav1beta1 "k8s.io/apimachinery/pkg/apis/meta/v1beta1"
	"k8s.io/apimachinery/pkg/runtime"
	"k8s.io/apimachinery/pkg/runtime/schema"
	"k8s.io/client-go/kubernetes/scheme"
)

type pbMarshaler interface {
	MarshalTo([]byte) (int, error)
}

type fieldEntry struct {
	number       int32
	kind         string // S, B, Z, I32, I64, D, M, MSS, MSB, MSM
	flags        string // bitmask expression
	targetProto  string
	jsonName     string
}

type messageEntry struct {
	protoName string
	special   string
	fields    []fieldEntry
}

func must[T any](v T, err error) T {
	if err != nil {
		panic(err)
	}
	return v
}

func goModDir(mod string) string {
	out := must(exec.Command("go", "list", "-m", "-f", "{{.Dir}}", mod).Output())
	return strings.TrimSpace(string(out))
}

func findProtoc() string {
	if p := os.Getenv("PROTOC"); p != "" {
		return p
	}
	if p, err := exec.LookPath("protoc"); err == nil && exec.Command(p, "--version").Run() == nil {
		return p
	}
	return "mise"
}

func buildFileDescriptorSet() map[string]*descriptorpb.DescriptorProto {
	tmpDir := must(os.MkdirTemp("", "k8s-proto-fds-"))
	defer os.RemoveAll(tmpDir)

	root := filepath.Join(tmpDir, "k8s.io")
	must(0, os.MkdirAll(root, 0o755))

	modules := []struct {
		mod     string
		relPath string
	}{
		{"k8s.io/api", "api"},
		{"k8s.io/apimachinery", "apimachinery"},
		{"k8s.io/apiextensions-api", "apiextensions-api"},
	}

	var protoFiles []string
	for _, m := range modules {
		dir := goModDir(m.mod)
		link := filepath.Join(root, m.relPath)
		must(0, os.Symlink(dir, link))
		must(0, filepath.WalkDir(dir, func(path string, d fs.DirEntry, err error) error {
			if err != nil {
				return err
			}
			if !d.IsDir() && strings.HasSuffix(d.Name(), ".proto") {
				rel := must(filepath.Rel(dir, path))
				protoFiles = append(protoFiles, filepath.ToSlash(filepath.Join("k8s.io", m.relPath, rel)))
			}
			return nil
		}))
	}
	slices.Sort(protoFiles)

	outPath := filepath.Join(tmpDir, "k8s.pb")
	protoc := findProtoc()
	var cmd *exec.Cmd
	if protoc == "mise" {
		args := append([]string{"x", "protoc@36.2", "--", "protoc", "-I", tmpDir, "--descriptor_set_out=" + outPath}, protoFiles...)
		cmd = exec.Command("mise", args...)
	} else {
		args := append([]string{"-I", tmpDir, "--descriptor_set_out=" + outPath}, protoFiles...)
		cmd = exec.Command(protoc, args...)
	}
	var stderr bytes.Buffer
	cmd.Stderr = &stderr
	if err := cmd.Run(); err != nil {
		panic(fmt.Sprintf("protoc failed: %v\n%s", err, stderr.String()))
	}

	raw := must(os.ReadFile(outPath))
	var fds descriptorpb.FileDescriptorSet
	if err := proto.Unmarshal(raw, &fds); err != nil {
		panic(err)
	}

	msgs := map[string]*descriptorpb.DescriptorProto{}
	var addMsg func(prefix string, d *descriptorpb.DescriptorProto)
	addMsg = func(prefix string, d *descriptorpb.DescriptorProto) {
		full := prefix + "." + d.GetName()
		msgs[full] = d
		for _, nested := range d.GetNestedType() {
			addMsg(full, nested)
		}
	}
	for _, f := range fds.GetFile() {
		pkg := f.GetPackage()
		for _, m := range f.GetMessageType() {
			addMsg(pkg, m)
		}
	}
	return msgs
}

func protoFullName(t reflect.Type) string {
	pkg := strings.ReplaceAll(t.PkgPath(), "-", "_")
	return strings.ReplaceAll(pkg, "/", ".") + "." + t.Name()
}

func specialKindFor(protoName string) string {
	switch protoName {
	case "k8s.io.apimachinery.pkg.apis.meta.v1.Time":
		return "Time"
	case "k8s.io.apimachinery.pkg.apis.meta.v1.MicroTime":
		return "MicroTime"
	case "k8s.io.apimachinery.pkg.apis.meta.v1.Duration":
		return "Duration"
	case "k8s.io.apimachinery.pkg.api.resource.Quantity":
		return "Quantity"
	case "k8s.io.apimachinery.pkg.util.intstr.IntOrString":
		return "IntOrString"
	case "k8s.io.apimachinery.pkg.apis.meta.v1.FieldsV1":
		return "FieldsV1"
	case "k8s.io.apimachinery.pkg.runtime.RawExtension":
		return "RawExtension"
	case "k8s.io.apiextensions_api.pkg.apis.apiextensions.v1.JSON",
		"k8s.io.apiextensions_api.pkg.apis.apiextensions.v1beta1.JSON":
		return "ApiExtensionsJson"
	case "k8s.io.apiextensions_api.pkg.apis.apiextensions.v1.JSONSchemaPropsOrBool",
		"k8s.io.apiextensions_api.pkg.apis.apiextensions.v1beta1.JSONSchemaPropsOrBool":
		return "JsonSchemaPropsOrBool"
	case "k8s.io.apiextensions_api.pkg.apis.apiextensions.v1.JSONSchemaPropsOrArray",
		"k8s.io.apiextensions_api.pkg.apis.apiextensions.v1beta1.JSONSchemaPropsOrArray":
		return "JsonSchemaPropsOrArray"
	case "k8s.io.apiextensions_api.pkg.apis.apiextensions.v1.JSONSchemaPropsOrStringArray",
		"k8s.io.apiextensions_api.pkg.apis.apiextensions.v1beta1.JSONSchemaPropsOrStringArray":
		return "JsonSchemaPropsOrStringArray"
	default:
		return "None"
	}
}

func scalarKind(t descriptorpb.FieldDescriptorProto_Type) string {
	switch t {
	case descriptorpb.FieldDescriptorProto_TYPE_STRING:
		return "S"
	case descriptorpb.FieldDescriptorProto_TYPE_BYTES:
		return "B"
	case descriptorpb.FieldDescriptorProto_TYPE_BOOL:
		return "Z"
	case descriptorpb.FieldDescriptorProto_TYPE_INT32:
		return "I32"
	case descriptorpb.FieldDescriptorProto_TYPE_INT64:
		return "I64"
	case descriptorpb.FieldDescriptorProto_TYPE_DOUBLE:
		return "D"
	case descriptorpb.FieldDescriptorProto_TYPE_MESSAGE:
		return "M"
	default:
		panic("unsupported proto field type: " + t.String())
	}
}

func main() {
	protoMsgs := buildFileDescriptorSet()

	s := runtime.NewScheme()
	must(0, scheme.AddToScheme(s))
	metav1.AddToGroupVersion(s, schema.GroupVersion{Version: "v1"})
	metav1.AddToGroupVersion(s, metav1.SchemeGroupVersion)
	must(0, metav1.AddMetaToScheme(s))
	must(0, metav1beta1.AddMetaToScheme(s))
	must(0, admissionv1.AddToScheme(s))
	must(0, admissionv1beta1.AddToScheme(s))
	must(0, apidiscoveryv2.AddToScheme(s))
	must(0, imagepolicyv1alpha1.AddToScheme(s))
	must(0, apiextv1.AddToScheme(s))
	must(0, apiextv1beta1.AddToScheme(s))

	pbType := reflect.TypeFor[pbMarshaler]()
	gvkToProto := map[schema.GroupVersionKind]string{}
	messages := map[string]*messageEntry{}

	var walkType func(t reflect.Type)
	var walkProtoMessage func(protoName string, goType reflect.Type)

	walkProtoMessage = func(protoName string, goType reflect.Type) {
		if _, exists := messages[protoName]; exists {
			return
		}
		md := protoMsgs[protoName]
		if md == nil {
			panic("missing proto descriptor for " + protoName)
		}

		// Handle slice-wrapper proto messages like ExtraValue / AttestationValue (Go []string -> proto { repeated string items = 1; }).
		if goType != nil && goType.Kind() == reflect.Slice && goType.Elem().Kind() == reflect.String {
			if len(md.GetField()) != 1 || md.GetField()[0].GetNumber() != 1 ||
				md.GetField()[0].GetType() != descriptorpb.FieldDescriptorProto_TYPE_STRING ||
				md.GetField()[0].GetLabel() != descriptorpb.FieldDescriptorProto_LABEL_REPEATED {
				panic("unexpected slice wrapper proto layout for " + protoName)
			}
			messages[protoName] = &messageEntry{
				protoName: protoName,
				special:   "StringListWrapper",
			}
			return
		}

		spec := specialKindFor(protoName)
		entry := &messageEntry{
			protoName: protoName,
			special:   spec,
		}
		messages[protoName] = entry

		// For self-contained special types with fixed wire layouts, only walk sub-messages they reference.
		switch spec {
		case "Time", "MicroTime", "Duration", "Quantity", "IntOrString", "FieldsV1", "RawExtension", "ApiExtensionsJson":
			return
		}

		byNum := map[int32]*descriptorpb.FieldDescriptorProto{}
		for _, fd := range md.GetField() {
			byNum[fd.GetNumber()] = fd
		}

		if goType == nil || goType.Kind() != reflect.Struct {
			panic("expected Go struct type for " + protoName)
		}

		for i := 0; i < goType.NumField(); i++ {
			f := goType.Field(i)
			if !f.IsExported() {
				continue
			}
			pbTag := f.Tag.Get("protobuf")
			if pbTag == "" || pbTag == "-" {
				continue
			}
			parts := strings.Split(pbTag, ",")
			if len(parts) < 2 {
				panic("bad protobuf tag on " + protoName + "." + f.Name + ": " + pbTag)
			}
			num := int32(must(strconv.ParseInt(parts[1], 10, 32)))
			fd := byNum[num]
			if fd == nil {
				panic(fmt.Sprintf("proto field %d not found on %s.%s", num, protoName, f.Name))
			}

			jsTag := f.Tag.Get("json")
			if jsTag == "-" {
				continue
			}
			jsName, jsRest, _ := strings.Cut(jsTag, ",")
			jsOpts := strings.Split(jsRest, ",")
			isInline := (f.Anonymous && jsName == "") || slices.Contains(jsOpts, "inline")
			omitEmpty := slices.Contains(jsOpts, "omitempty")
			omitZero := slices.Contains(jsOpts, "omitzero")
			isPointer := f.Type.Kind() == reflect.Pointer

			if !isInline && jsName == "" {
				jsName = f.Name
			}

			ft := f.Type
			if ft.Kind() == reflect.Pointer {
				ft = ft.Elem()
			}

			var kind string
			var targetProto string
			var flagParts []string

			if fd.GetType() == descriptorpb.FieldDescriptorProto_TYPE_MESSAGE {
				tn := strings.TrimPrefix(fd.GetTypeName(), ".")
				nested := protoMsgs[tn]
				if nested != nil && nested.GetOptions().GetMapEntry() {
					// Protobuf map<string, V>
					kf := nested.GetField()[0]
					vf := nested.GetField()[1]
					if kf.GetType() != descriptorpb.FieldDescriptorProto_TYPE_STRING {
						panic("non-string map key on " + protoName + "." + f.Name)
					}
					switch vf.GetType() {
					case descriptorpb.FieldDescriptorProto_TYPE_STRING:
						kind = "MSS"
					case descriptorpb.FieldDescriptorProto_TYPE_BYTES:
						kind = "MSB"
					case descriptorpb.FieldDescriptorProto_TYPE_MESSAGE:
						kind = "MSM"
						targetProto = strings.TrimPrefix(vf.GetTypeName(), ".")
						if ft.Kind() != reflect.Map {
							panic("expected Go map for " + protoName + "." + f.Name)
						}
						valType := ft.Elem()
						if valType.Kind() == reflect.Pointer {
							valType = valType.Elem()
						}
						walkProtoMessage(targetProto, valType)
					default:
						panic("unsupported map value type on " + protoName + "." + f.Name + ": " + vf.GetType().String())
					}
				} else {
					kind = "M"
					targetProto = tn
					elemType := ft
					if fd.GetLabel() == descriptorpb.FieldDescriptorProto_LABEL_REPEATED {
						flagParts = append(flagParts, "R")
						if elemType.Kind() == reflect.Slice {
							elemType = elemType.Elem()
						}
					}
					if elemType.Kind() == reflect.Pointer {
						elemType = elemType.Elem()
					}
					walkProtoMessage(targetProto, elemType)
				}
			} else {
				kind = scalarKind(fd.GetType())
				if fd.GetLabel() == descriptorpb.FieldDescriptorProto_LABEL_REPEATED {
					flagParts = append(flagParts, "R")
				}
			}

			if isInline {
				flagParts = append(flagParts, "In")
			}
			if isPointer {
				flagParts = append(flagParts, "P")
			}
			if omitEmpty {
				flagParts = append(flagParts, "Oe")
			}
			if omitZero {
				flagParts = append(flagParts, "Oz")
			}
			flags := "N"
			if len(flagParts) > 0 {
				flags = strings.Join(flagParts, "|")
			}

			entry.fields = append(entry.fields, fieldEntry{
				number:      num,
				kind:        kind,
				flags:       flags,
				targetProto: targetProto,
				jsonName:    jsName,
			})
		}

		slices.SortFunc(entry.fields, func(a, b fieldEntry) int {
			return int(a.number - b.number)
		})
	}

	walkType = func(t reflect.Type) {
		walkProtoMessage(protoFullName(t), t)
	}

	for gvk, t := range s.AllKnownTypes() {
		if gvk.Version == runtime.APIVersionInternal {
			continue
		}
		if !reflect.PointerTo(t).Implements(pbType) {
			continue
		}
		gvkToProto[gvk] = protoFullName(t)
		walkType(t)
	}
	// Also ensure meta.k8s.io/v1 Status and metav1.Duration are available.
	statusGvk := schema.GroupVersionKind{Group: "meta.k8s.io", Version: "v1", Kind: "Status"}
	gvkToProto[statusGvk] = protoFullName(reflect.TypeFor[metav1.Status]())
	walkType(reflect.TypeFor[metav1.Status]())
	walkType(reflect.TypeFor[metav1.Duration]())
	walkType(reflect.TypeFor[metav1.WatchEvent]())
	walkType(reflect.TypeFor[metav1.List]())

	// Assign stable deterministic integer IDs to all messages (0 = invalid sentinel, 1..N = valid).
	msgNames := slices.Sorted(maps.Keys(messages))
	msgIds := make(map[string]int, len(msgNames))
	for i, name := range msgNames {
		msgIds[name] = i + 1
	}

	// Verify no JSON property name collisions between a struct and its inline children.
	var collectJsonNames func(name string) map[string]bool
	collectJsonNames = func(name string) map[string]bool {
		res := map[string]bool{}
		m := messages[name]
		for _, f := range m.fields {
			if strings.Contains(f.flags, "In") {
				for k := range collectJsonNames(f.targetProto) {
					if res[k] {
						panic("inline JSON name collision on " + name + ": " + k)
					}
					res[k] = true
				}
			} else if f.jsonName != "" {
				if res[f.jsonName] {
					panic("duplicate JSON name on " + name + ": " + f.jsonName)
				}
				res[f.jsonName] = true
			}
		}
		return res
	}
	for _, name := range msgNames {
		if messages[name].special == "None" {
			collectJsonNames(name)
		}
	}

	// Build flat field table and message metadata.
	var flatFields []fieldEntry
	type msgMeta struct {
		start   int
		count   int
		special string
		name    string
	}
	msgMetas := make([]msgMeta, len(msgNames)+1) // index 0 unused
	for i, name := range msgNames {
		m := messages[name]
		start := len(flatFields)
		flatFields = append(flatFields, m.fields...)
		msgMetas[i+1] = msgMeta{
			start:   start,
			count:   len(m.fields),
			special: m.special,
			name:    name,
		}
	}

	// Compress standard metav1 options/WatchEvent GVKs shared by every built-in GroupVersion.
	metaOptionKinds := []string{"CreateOptions", "DeleteOptions", "GetOptions", "ListOptions", "PatchOptions", "UpdateOptions", "WatchEvent"}
	metaOptionMsgIds := map[string]int{
		"CreateOptions": msgIds["k8s.io.apimachinery.pkg.apis.meta.v1.CreateOptions"],
		"DeleteOptions": msgIds["k8s.io.apimachinery.pkg.apis.meta.v1.DeleteOptions"],
		"GetOptions":    msgIds["k8s.io.apimachinery.pkg.apis.meta.v1.GetOptions"],
		"ListOptions":   msgIds["k8s.io.apimachinery.pkg.apis.meta.v1.ListOptions"],
		"PatchOptions":  msgIds["k8s.io.apimachinery.pkg.apis.meta.v1.PatchOptions"],
		"UpdateOptions": msgIds["k8s.io.apimachinery.pkg.apis.meta.v1.UpdateOptions"],
		"WatchEvent":    msgIds["k8s.io.apimachinery.pkg.apis.meta.v1.WatchEvent"],
	}
	gvsSet := map[schema.GroupVersion]bool{}
	for gvk := range gvkToProto {
		gvsSet[gvk.GroupVersion()] = true
	}
	var metaGroupVersions []schema.GroupVersion
	for gv := range gvsSet {
		allMatch := true
		for _, k := range metaOptionKinds {
			pn, ok := gvkToProto[gv.WithKind(k)]
			if !ok || msgIds[pn] != metaOptionMsgIds[k] {
				allMatch = false
				break
			}
		}
		if allMatch {
			metaGroupVersions = append(metaGroupVersions, gv)
			for _, k := range metaOptionKinds {
				delete(gvkToProto, gv.WithKind(k))
			}
		}
	}
	slices.SortFunc(metaGroupVersions, func(a, b schema.GroupVersion) int {
		if c := strings.Compare(a.Group, b.Group); c != 0 {
			return c
		}
		return strings.Compare(a.Version, b.Version)
	})

	sortedGvks := slices.Collect(maps.Keys(gvkToProto))
	slices.SortFunc(sortedGvks, func(a, b schema.GroupVersionKind) int {
		if c := strings.Compare(a.Group, b.Group); c != 0 {
			return c
		}
		if c := strings.Compare(a.Version, b.Version); c != 0 {
			return c
		}
		return strings.Compare(a.Kind, b.Kind)
	})

	// Emit C# file.
	fmt.Printf(`// <auto-generated />
// Generated by KubeMachinery.Tests/GenerateProtobufSchema.go from Kubernetes v0.38.0 (protoc FileDescriptorSet + Go API types).
// Total messages: %d, total fields: %d, explicit GVKs: %d, built-in meta GroupVersions: %d.
using System.Collections.Frozen;
using KubeMachinery.Schema;

namespace KubeMachinery.Serialization;

internal static class KubeProtobufSchema
{
    private const ProtoFieldKind S = ProtoFieldKind.String;
    private const ProtoFieldKind B = ProtoFieldKind.Bytes;
    private const ProtoFieldKind Z = ProtoFieldKind.Bool;
    private const ProtoFieldKind I32 = ProtoFieldKind.Int32;
    private const ProtoFieldKind I64 = ProtoFieldKind.Int64;
    private const ProtoFieldKind D = ProtoFieldKind.Double;
    private const ProtoFieldKind M = ProtoFieldKind.Message;
    private const ProtoFieldKind MSS = ProtoFieldKind.MapStringString;
    private const ProtoFieldKind MSB = ProtoFieldKind.MapStringBytes;
    private const ProtoFieldKind MSM = ProtoFieldKind.MapStringMessage;

    private const ProtoFieldFlags N = ProtoFieldFlags.None;
    private const ProtoFieldFlags R = ProtoFieldFlags.Repeated;
    private const ProtoFieldFlags In = ProtoFieldFlags.Inline;
    private const ProtoFieldFlags P = ProtoFieldFlags.IsPointer;
    private const ProtoFieldFlags Oe = ProtoFieldFlags.OmitEmpty;
    private const ProtoFieldFlags Oz = ProtoFieldFlags.OmitZero;

    internal const ushort WatchEventMessageId = %d;
    internal const ushort StatusMessageId = %d;

    internal static readonly ProtoMessageDef[] Messages =
    [
        default, // 0 = invalid sentinel
`, len(msgNames), len(flatFields), len(sortedGvks), len(metaGroupVersions),
		msgIds["k8s.io.apimachinery.pkg.apis.meta.v1.WatchEvent"],
		msgIds["k8s.io.apimachinery.pkg.apis.meta.v1.Status"])

	for i := 1; i < len(msgMetas); i++ {
		m := msgMetas[i]
		if (i-1)%4 == 0 {
			fmt.Print("        ")
		} else {
			fmt.Print(" ")
		}
		if m.special == "None" {
			fmt.Printf("new(%d, %d, 0),", m.start, m.count)
		} else {
			fmt.Printf("new(%d, %d, ProtoSpecialKind.%s),", m.start, m.count, m.special)
		}
		if i%4 == 0 || i == len(msgMetas)-1 {
			fmt.Println()
		}
	}
	fmt.Println("    ];")
	fmt.Println()
	fmt.Println("    internal static readonly ProtoFieldDef[] Fields =")
	fmt.Println("    [")
	for _, f := range flatFields {
		tid := 0
		if f.targetProto != "" {
			tid = msgIds[f.targetProto]
			if tid == 0 {
				panic("missing message id for " + f.targetProto)
			}
		}
		fmt.Printf("        new(%d, %s, %s, %d, %q),\n", f.number, f.kind, f.flags, tid, f.jsonName)
	}
	fmt.Println("    ];")
	fmt.Println()

	fmt.Println("    private static readonly (string Group, string Version, string Kind, ushort Id)[] ExplicitGvks =")
	fmt.Println("    [")
	for _, gvk := range sortedGvks {
		id := msgIds[gvkToProto[gvk]]
		fmt.Printf("        (%q, %q, %q, %d),\n", gvk.Group, gvk.Version, gvk.Kind, id)
	}
	fmt.Println("    ];")
	fmt.Println()

	fmt.Println("    private static readonly (string Group, string Version)[] MetaOptionGroupVersions =")
	fmt.Println("    [")
	for _, gv := range metaGroupVersions {
		fmt.Printf("        (%q, %q),\n", gv.Group, gv.Version)
	}
	fmt.Println("    ];")
	fmt.Println()

	fmt.Printf(`    private static readonly (string Kind, ushort Id)[] MetaOptionKinds =
    [
        ("CreateOptions", %d),
        ("DeleteOptions", %d),
        ("GetOptions", %d),
        ("ListOptions", %d),
        ("PatchOptions", %d),
        ("UpdateOptions", %d),
        ("WatchEvent", %d),
    ];

    private static readonly FrozenDictionary<GroupVersionKind, ushort> GvkToMessageId = BuildGvkMap();

    internal static IReadOnlyCollection<GroupVersionKind> SupportedGroupVersionKinds => GvkToMessageId.Keys;

    internal static bool TryGetMessageId(GroupVersionKind gvk, out ushort messageId) =>
        GvkToMessageId.TryGetValue(gvk, out messageId);

    private static FrozenDictionary<GroupVersionKind, ushort> BuildGvkMap()
    {
        var map = new Dictionary<GroupVersionKind, ushort>(ExplicitGvks.Length + MetaOptionGroupVersions.Length * MetaOptionKinds.Length);
        foreach (var (group, version, kind, id) in ExplicitGvks)
        {
            map[new GroupVersionKind(group, version, kind)] = id;
        }

        foreach (var (group, version) in MetaOptionGroupVersions)
        {
            foreach (var (kind, id) in MetaOptionKinds)
            {
                map[new GroupVersionKind(group, version, kind)] = id;
            }
        }

        return map.ToFrozenDictionary();
    }
}
`,
		metaOptionMsgIds["CreateOptions"],
		metaOptionMsgIds["DeleteOptions"],
		metaOptionMsgIds["GetOptions"],
		metaOptionMsgIds["ListOptions"],
		metaOptionMsgIds["PatchOptions"],
		metaOptionMsgIds["UpdateOptions"],
		metaOptionMsgIds["WatchEvent"])
}
