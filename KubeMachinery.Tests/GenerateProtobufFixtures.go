//go:build ignore

// Regenerate upstream Kubernetes v0.38.0 Protobuf wire fixtures from ref/controller-runtime:
//
//	cd /path/to/ref/controller-runtime
//	go run /path/to/KubeMachinery.Tests/GenerateProtobufFixtures.go > /path/to/KubeMachinery.Tests/ProtobufFixtures.g.cs
package main

import (
	"bytes"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"time"

	appsv1 "k8s.io/api/apps/v1"
	authnv1 "k8s.io/api/authentication/v1"
	corev1 "k8s.io/api/core/v1"
	apiextv1 "k8s.io/apiextensions-api/pkg/apis/apiextensions/v1"
	"k8s.io/apimachinery/pkg/api/resource"
	metav1 "k8s.io/apimachinery/pkg/apis/meta/v1"
	"k8s.io/apimachinery/pkg/runtime"
	"k8s.io/apimachinery/pkg/runtime/serializer/protobuf"
	"k8s.io/apimachinery/pkg/runtime/serializer/streaming"
	"k8s.io/apimachinery/pkg/util/intstr"
	"k8s.io/apimachinery/pkg/watch"
	"k8s.io/client-go/kubernetes/scheme"
	restwatch "k8s.io/client-go/rest/watch"
)

func must[T any](v T, err error) T {
	if err != nil {
		panic(err)
	}
	return v
}

func ptr[T any](v T) *T { return &v }

func encodePb(s runtime.Encoder, obj runtime.Object) []byte {
	var buf bytes.Buffer
	if err := s.Encode(obj, &buf); err != nil {
		panic(err)
	}
	return buf.Bytes()
}

func encodeJson(obj any) string {
	return string(must(json.Marshal(obj)))
}

func main() {
	s := runtime.NewScheme()
	must(0, scheme.AddToScheme(s))
	metav1.AddToGroupVersion(s, corev1.SchemeGroupVersion)
	must(0, apiextv1.AddToScheme(s))

	pbSer := protobuf.NewSerializer(s, s)
	pbRaw := protobuf.NewRawSerializer(s, s)

	created := metav1.NewTime(time.Date(2026, 5, 1, 12, 34, 56, 0, time.UTC))
	managedTime := metav1.NewTime(time.Date(2026, 5, 1, 12, 35, 0, 0, time.UTC))

	pod := &corev1.Pod{
		TypeMeta: metav1.TypeMeta{APIVersion: "v1", Kind: "Pod"},
		ObjectMeta: metav1.ObjectMeta{
			Name:              "web-0",
			Namespace:         "prod",
			UID:               "11111111-2222-3333-4444-555555555555",
			ResourceVersion:   "42",
			Generation:        3,
			CreationTimestamp: created,
			Labels:            map[string]string{"app": "web", "tier": "frontend"},
			Annotations:       map[string]string{"note": "中文✓"},
			Finalizers:        []string{"example.io/cleanup"},
			OwnerReferences: []metav1.OwnerReference{
				{
					APIVersion:         "apps/v1",
					Kind:               "ReplicaSet",
					Name:               "web-rs",
					UID:                "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
					Controller:         ptr(true),
					BlockOwnerDeletion: ptr(false),
				},
			},
			ManagedFields: []metav1.ManagedFieldsEntry{
				{
					Manager:    "kubectl",
					Operation:  metav1.ManagedFieldsOperationApply,
					APIVersion: "v1",
					Time:       &managedTime,
					FieldsType: "FieldsV1",
					FieldsV1:   metav1.NewFieldsV1(`{"f:metadata":{"f:labels":{"f:app":{}}}}`),
				},
			},
		},
		Spec: corev1.PodSpec{
			TerminationGracePeriodSeconds: ptr(int64(0)),
			ActiveDeadlineSeconds:         ptr(int64(300)),
			HostNetwork:                   true,
			SecurityContext: &corev1.PodSecurityContext{
				RunAsNonRoot:       ptr(true),
				RunAsUser:          ptr(int64(1000)),
				SupplementalGroups: []int64{2000, 3000},
			},
			Volumes: []corev1.Volume{
				{
					Name: "cfg",
					VolumeSource: corev1.VolumeSource{
						ConfigMap: &corev1.ConfigMapVolumeSource{
							LocalObjectReference: corev1.LocalObjectReference{Name: "app-config"},
							DefaultMode:          ptr(int32(420)),
							Optional:             ptr(false),
						},
					},
				},
			},
			Containers: []corev1.Container{
				{
					Name:  "app",
					Image: "nginx:1.27",
					Args:  []string{"--port", "8080", "中文"},
					Ports: []corev1.ContainerPort{
						{Name: "http", ContainerPort: 8080, Protocol: corev1.ProtocolTCP},
					},
					Resources: corev1.ResourceRequirements{
						Requests: corev1.ResourceList{
							corev1.ResourceCPU:    resource.MustParse("250m"),
							corev1.ResourceMemory: resource.MustParse("128Mi"),
						},
						Limits: corev1.ResourceList{
							corev1.ResourceCPU:    resource.MustParse("1"),
							corev1.ResourceMemory: resource.MustParse("512Mi"),
						},
					},
					ReadinessProbe: &corev1.Probe{
						ProbeHandler: corev1.ProbeHandler{
							HTTPGet: &corev1.HTTPGetAction{
								Path: "/ready",
								Port: intstr.FromString("http"),
							},
						},
						InitialDelaySeconds: 5,
					},
					LivenessProbe: &corev1.Probe{
						ProbeHandler: corev1.ProbeHandler{
							HTTPGet: &corev1.HTTPGetAction{
								Path: "/live",
								Port: intstr.FromInt32(8080),
							},
						},
					},
					SecurityContext: &corev1.SecurityContext{
						AllowPrivilegeEscalation: ptr(false),
						ReadOnlyRootFilesystem:   ptr(true),
					},
				},
			},
		},
	}

	deployment := &appsv1.Deployment{
		TypeMeta: metav1.TypeMeta{APIVersion: "apps/v1", Kind: "Deployment"},
		ObjectMeta: metav1.ObjectMeta{
			Name:            "demo",
			Namespace:       "default",
			ResourceVersion: "1234",
			Labels:          map[string]string{"app": "nginx", "test.example.io/label": "hello"},
		},
		Spec: appsv1.DeploymentSpec{
			Replicas: ptr(int32(0)),
			Selector: &metav1.LabelSelector{
				MatchLabels: map[string]string{"app": "nginx"},
			},
			Template: corev1.PodTemplateSpec{
				ObjectMeta: metav1.ObjectMeta{
					Labels: map[string]string{"app": "nginx"},
				},
				Spec: corev1.PodSpec{
					Containers: []corev1.Container{
						{
							Name:  "web",
							Image: "example.io/example:v2",
							Args:  []string{"--test", "中文"},
							Resources: corev1.ResourceRequirements{
								Requests: corev1.ResourceList{
									corev1.ResourceCPU:    resource.MustParse("100m"),
									corev1.ResourceMemory: resource.MustParse("64Mi"),
								},
							},
							ReadinessProbe: &corev1.Probe{
								ProbeHandler: corev1.ProbeHandler{
									HTTPGet: &corev1.HTTPGetAction{
										Path: "/ready",
										Port: intstr.FromString("https"),
									},
								},
							},
						},
					},
				},
			},
		},
	}

	configMap := &corev1.ConfigMap{
		TypeMeta: metav1.TypeMeta{APIVersion: "v1", Kind: "ConfigMap"},
		ObjectMeta: metav1.ObjectMeta{
			Name:            "cfg",
			Namespace:       "default",
			ResourceVersion: "1234",
			Labels:          map[string]string{"app": "nginx"},
		},
		Immutable: ptr(true),
		Data:      map[string]string{"abc": "000", "unicode": "中文✓", "empty": ""},
		BinaryData: map[string][]byte{
			"bin":   {0x00, 0x01, 0x02, 0xfe, 0xff},
			"empty": {},
		},
	}

	secret := &corev1.Secret{
		TypeMeta: metav1.TypeMeta{APIVersion: "v1", Kind: "Secret"},
		ObjectMeta: metav1.ObjectMeta{
			Name:      "tls-creds",
			Namespace: "default",
		},
		Immutable: ptr(false),
		Type:      corev1.SecretTypeTLS,
		Data: map[string][]byte{
			"tls.crt": []byte("-----BEGIN CERT-----\n"),
			"raw":     {0x00, 0xde, 0xad, 0xbe, 0xef},
		},
	}

	podList := &corev1.PodList{
		TypeMeta: metav1.TypeMeta{APIVersion: "v1", Kind: "PodList"},
		ListMeta: metav1.ListMeta{
			ResourceVersion:    "456",
			Continue:           "eyJ2IjoibWV0YS5rOHMuaW8vdjEifQ==",
			RemainingItemCount: ptr(int64(5)),
		},
		Items: []corev1.Pod{
			{
				ObjectMeta: metav1.ObjectMeta{
					Name:            "pod-a",
					Namespace:       "default",
					ResourceVersion: "455",
					Labels:          map[string]string{"app": "web"},
				},
				Spec: corev1.PodSpec{
					Containers: []corev1.Container{
						{Name: "c1", Image: "busybox:1.36"},
					},
				},
			},
		},
	}

	status := &metav1.Status{
		TypeMeta: metav1.TypeMeta{APIVersion: "v1", Kind: "Status"},
		ListMeta: metav1.ListMeta{ResourceVersion: "77"},
		Status:   metav1.StatusFailure,
		Message:  `pods "web-0" already exists`,
		Reason:   metav1.StatusReasonAlreadyExists,
		Code:     409,
		Details: &metav1.StatusDetails{
			Name:              "web-0",
			Kind:              "pods",
			RetryAfterSeconds: 2,
			Causes: []metav1.StatusCause{
				{Type: metav1.CauseTypeFieldValueDuplicate, Message: "duplicate name", Field: "metadata.name"},
			},
		},
	}

	propagation := metav1.DeletePropagationForeground
	deleteOptions := &metav1.DeleteOptions{
		TypeMeta:           metav1.TypeMeta{APIVersion: "v1", Kind: "DeleteOptions"},
		GracePeriodSeconds: ptr(int64(0)),
		PropagationPolicy:  &propagation,
		DryRun:             []string{"All"},
		Preconditions:      &metav1.Preconditions{UID: ptr(pod.UID), ResourceVersion: ptr("42")},
	}

	tokenReview := &authnv1.TokenReview{
		TypeMeta: metav1.TypeMeta{APIVersion: "authentication.k8s.io/v1", Kind: "TokenReview"},
		Spec:     authnv1.TokenReviewSpec{Token: "secret-tok", Audiences: []string{"api"}},
		Status: authnv1.TokenReviewStatus{
			Authenticated: true,
			User: authnv1.UserInfo{
				Username: "alice",
				Groups:   []string{"system:authenticated"},
				Extra: map[string]authnv1.ExtraValue{
					"scopes": {"read", "write"},
					"empty":  {},
				},
			},
		},
	}

	crd := &apiextv1.CustomResourceDefinition{
		TypeMeta: metav1.TypeMeta{APIVersion: "apiextensions.k8s.io/v1", Kind: "CustomResourceDefinition"},
		ObjectMeta: metav1.ObjectMeta{
			Name: "widgets.example.io",
		},
		Spec: apiextv1.CustomResourceDefinitionSpec{
			Group: "example.io",
			Scope: apiextv1.NamespaceScoped,
			Names: apiextv1.CustomResourceDefinitionNames{
				Plural:   "widgets",
				Singular: "widget",
				Kind:     "Widget",
			},
			Versions: []apiextv1.CustomResourceDefinitionVersion{
				{
					Name:    "v1",
					Served:  true,
					Storage: true,
					Schema: &apiextv1.CustomResourceValidation{
						OpenAPIV3Schema: &apiextv1.JSONSchemaProps{
							Type: "object",
							Properties: map[string]apiextv1.JSONSchemaProps{
								"replicas": {
									Type:    "integer",
									Minimum: ptr(0.0),
									Maximum: ptr(10.5),
									Default: &apiextv1.JSON{Raw: []byte(`3`)},
								},
								"labels": {
									Type: "object",
									AdditionalProperties: &apiextv1.JSONSchemaPropsOrBool{
										Allows: true,
										Schema: &apiextv1.JSONSchemaProps{Type: "string"},
									},
								},
								"strict": {
									Type: "object",
									AdditionalProperties: &apiextv1.JSONSchemaPropsOrBool{
										Allows: false,
									},
								},
							},
						},
					},
				},
			},
		},
	}

	// Build length-delimited WatchEvent stream using official client-go/rest/watch + streaming + protobuf.LengthDelimitedFramer.
	var watchBuf bytes.Buffer
	frameWriter := protobuf.LengthDelimitedFramer.NewFrameWriter(&watchBuf)
	streamEncoder := streaming.NewEncoder(frameWriter, pbRaw)
	watchEncoder := restwatch.NewEncoder(streamEncoder, pbSer)

	bookmarkPod := &corev1.Pod{
		TypeMeta:   metav1.TypeMeta{APIVersion: "v1", Kind: "Pod"},
		ObjectMeta: metav1.ObjectMeta{ResourceVersion: "999"},
	}

	events := []watch.Event{
		{Type: watch.Added, Object: pod},
		{Type: watch.Modified, Object: deployment},
		{Type: watch.Deleted, Object: configMap},
		{Type: watch.Bookmark, Object: bookmarkPod},
		{Type: watch.Error, Object: status},
	}
	for _, ev := range events {
		if err := watchEncoder.Encode(&ev); err != nil {
			panic(err)
		}
	}

	type fixture struct {
		name string
		obj  runtime.Object
	}
	fixtures := []fixture{
		{"Pod", pod},
		{"Deployment", deployment},
		{"ConfigMap", configMap},
		{"Secret", secret},
		{"PodList", podList},
		{"Status", status},
		{"DeleteOptions", deleteOptions},
		{"TokenReview", tokenReview},
		{"CustomResourceDefinition", crd},
	}

	fmt.Println(`// <auto-generated />
// Generated by KubeMachinery.Tests/GenerateProtobufFixtures.go using official k8s.io/{api,apimachinery,apiextensions-api,client-go}@v0.38.0.
namespace KubeMachinery.Tests;

internal static class ProtobufFixtures
{`)
	for _, fx := range fixtures {
		pb := encodePb(pbSer, fx.obj)
		js := encodeJson(fx.obj)
		fmt.Printf("    public static readonly byte[] %sPb = Convert.FromBase64String(%q);\n", fx.name, base64.StdEncoding.EncodeToString(pb))
		fmt.Printf("    public const string %sJson = %q;\n\n", fx.name, js)
	}
	fmt.Printf("    public static readonly byte[] WatchStreamPb = Convert.FromBase64String(%q);\n", base64.StdEncoding.EncodeToString(watchBuf.Bytes()))
	fmt.Println("}")
}
