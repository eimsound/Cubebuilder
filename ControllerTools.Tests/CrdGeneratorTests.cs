using System.Text.Json.Nodes;
using ControllerTools.Crd;
using ControllerTools.Loader;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;

namespace ControllerTools.Tests;

public sealed class CrdGeneratorTests
{
    [Fact]
    public void Generate_ProducesMultiVersionCrdWithFullOpenApiSchemaAndSubresources()
    {
        const string groupInfoV1 = """
            // +groupName=batch.tutorial.kubebuilder.io
            // +versionName=v1
            """;

        const string cronJobV1 = """
            using System;
            using System.Collections.Generic;
            using System.ComponentModel.DataAnnotations;
            using System.Text.Json;
            using System.Text.Json.Nodes;
            using System.Text.Json.Serialization;
            using k8s.Models;
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace Tutorial.Api.V1;

            public enum ConcurrencyPolicy
            {
                Allow,
                Forbid,
                Replace
            }

            /// <summary>
            /// CronJob is the Schema for the cronjobs API.
            /// </summary>
            [KubebuilderObject(Root = true)]
            [KubebuilderResource(ShortNames = new[] { "cj" }, Categories = new[] { "all" })]
            [KubebuilderStorageVersion]
            [KubebuilderSubresourceStatus]
            [KubebuilderSubresourceScale(SpecReplicasPath = ".spec.replicas", StatusReplicasPath = ".status.activeCount", LabelSelectorPath = ".status.selector")]
            [KubebuilderPrintColumn(Name = "Schedule", Type = "string", JsonPath = ".spec.schedule")]
            [KubebuilderPrintColumn(Name = "Age", Type = "date", JsonPath = ".metadata.creationTimestamp", Priority = 1)]
            public partial class CronJob : CustomResource<CronJobSpec, CronJobStatus>
            {
            }

            /// <summary>
            /// CronJobSpec defines the desired state of CronJob.
            /// </summary>
            // +kubebuilder:validation:XValidation:rule="self.replicas >= 0",message="replicas cannot be negative"
            public partial class CronJobSpec
            {
                /// <summary>
                /// The schedule in Cron format.
                /// </summary>
                [Required]
                [MinLength(1)]
                [MaxLength(128)]
                [RegularExpression("^.+$")]
                public string Schedule { get; set; } = string.Empty;

                /// <summary>
                /// Desired replicas count.
                /// </summary>
                [KubebuilderValidation(Minimum = 0, Maximum = 10, ExclusiveMaximum = true, MultipleOf = 1)]
                [KubebuilderDefault(1)]
                public int Replicas { get; set; } = 1;

                public long TimeoutSeconds { get; set; }
                public double CpuWeight { get; set; }
                public bool Suspend { get; set; }
                public DateTime? LastScheduledAt { get; set; }
                public Guid? CorrelationId { get; set; }
                public byte[]? Payload { get; set; }
                public ConcurrencyPolicy Policy { get; set; } = ConcurrencyPolicy.Allow;

                [KubebuilderValidation(MinItems = 1, MaxItems = 5, UniqueItems = true, ListType = "set")]
                public List<string>? Args { get; set; }

                [KubebuilderValidation(MinProperties = 0, MaxProperties = 20, MapType = "granular")]
                public Dictionary<string, string>? Env { get; set; }

                public IntOrString? TargetPort { get; set; }
                public ResourceQuantity? MemoryLimit { get; set; }
                public JsonElement? RawConfig { get; set; }
                public UnstructuredObject? EmbeddedObj { get; set; }

                [JsonPropertyName("custom_tag")]
                [KubebuilderValidation(Nullable = true, Optional = true)]
                public string? CustomTag { get; set; }

                [JsonIgnore]
                public string InternalOnly { get; set; } = string.Empty;
            }

            public partial class CronJobStatus
            {
                public int ActiveCount { get; set; }
                public string? Selector { get; set; }
            }
            """;

        const string cronJobV1Alpha1 = """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace Tutorial.Api.V1Alpha1;

            // +kubebuilder:object:root=true
            // +kubebuilder:deprecatedversion:warning="batch.tutorial.kubebuilder.io/v1alpha1 CronJob is deprecated"
            [KubebuilderResource(Group = "batch.tutorial.kubebuilder.io", Version = "v1alpha1")]
            public partial class CronJob : CustomResource<CronJobAlphaSpec>
            {
            }

            public partial class CronJobAlphaSpec
            {
                public string Schedule { get; set; } = string.Empty;
            }
            """;

        const string skippedVersion = """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace Tutorial.Api.V1Beta1;

            [KubebuilderObject(Root = true)]
            [KubebuilderResource(Group = "batch.tutorial.kubebuilder.io", Version = "v1beta1")]
            [KubebuilderSkipVersion]
            public partial class CronJob : CustomResource
            {
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/GroupVersionInfo.cs"] = groupInfoV1,
            ["/workspace/Api/V1/CronJob.cs"] = cronJobV1,
            ["/workspace/Api/V1Alpha1/CronJob.cs"] = cronJobV1Alpha1,
            ["/workspace/Api/V1Beta1/CronJob.cs"] = skippedVersion
        });

        var gen = new CrdGenerator(new CrdGeneratorOptions { AllowDangerousTypes = true });
        var crds = gen.Generate(loaded);

        Assert.Single(crds);
        var crd = crds[0];
        Assert.Equal("batch.tutorial.kubebuilder.io_cronjobs.yaml", crd.FileName);
        Assert.Equal("batch.tutorial.kubebuilder.io", crd.Group);
        Assert.Equal("CronJob", crd.Kind);
        Assert.Equal("cronjobs", crd.Plural);

        // Parse back generated YAML via UnstructuredObject to verify valid Kubernetes YAML
        var parsed = UnstructuredObject.FromYaml(crd.YamlContent);
        Assert.Equal("apiextensions.k8s.io/v1", parsed.ApiVersion);
        Assert.Equal("CustomResourceDefinition", parsed.Kind);
        Assert.Equal("cronjobs.batch.tutorial.kubebuilder.io", parsed.Name);
        Assert.Equal("batch.tutorial.kubebuilder.io", parsed.GetNestedString("spec", "group"));
        Assert.Equal("Namespaced", parsed.GetNestedString("spec", "scope"));
        Assert.Equal("CronJob", parsed.GetNestedString("spec", "names", "kind"));
        Assert.Equal("CronJobList", parsed.GetNestedString("spec", "names", "listKind"));
        Assert.Equal("cronjobs", parsed.GetNestedString("spec", "names", "plural"));
        Assert.Equal("cronjob", parsed.GetNestedString("spec", "names", "singular"));
        Assert.Contains("cj", parsed.GetNestedStringSlice("spec", "names", "shortNames"));
        Assert.Contains("all", parsed.GetNestedStringSlice("spec", "names", "categories"));

        var versions = parsed.GetNestedArray("spec", "versions");
        Assert.NotNull(versions);
        Assert.Equal(2, versions.Count); // v1alpha1 then v1 (Kubernetes version order); v1beta1 was skipped!

        var v1alpha1 = versions[0]!.AsObject();
        var v1 = versions[1]!.AsObject();

        Assert.Equal("v1alpha1", v1alpha1["name"]!.GetValue<string>());
        Assert.False(v1alpha1["storage"]!.GetValue<bool>());
        Assert.True(v1alpha1["deprecated"]!.GetValue<bool>());
        Assert.Contains("deprecated", v1alpha1["deprecationWarning"]!.GetValue<string>());

        Assert.Equal("v1", v1["name"]!.GetValue<string>());
        Assert.True(v1["storage"]!.GetValue<bool>());
        Assert.True(v1["served"]!.GetValue<bool>());

        // Check subresources on v1
        var subresources = v1["subresources"]!.AsObject();
        Assert.True(subresources.ContainsKey("status"));
        var scale = subresources["scale"]!.AsObject();
        Assert.Equal(".spec.replicas", scale["specReplicasPath"]!.GetValue<string>());
        Assert.Equal(".status.activeCount", scale["statusReplicasPath"]!.GetValue<string>());
        Assert.Equal(".status.selector", scale["labelSelectorPath"]!.GetValue<string>());

        // Check printcolumns on v1
        var cols = v1["additionalPrinterColumns"]!.AsArray();
        Assert.Equal(2, cols.Count);
        Assert.Equal("Schedule", cols[0]!.AsObject()["name"]!.GetValue<string>());

        // Check OpenAPI v3 schema details on v1
        var rootSchema = v1["schema"]!.AsObject()["openAPIV3Schema"]!.AsObject();
        Assert.Equal("CronJob is the Schema for the cronjobs API.", rootSchema["description"]!.GetValue<string>());
        var specSchema = rootSchema["properties"]!.AsObject()["spec"]!.AsObject();
        var specProps = specSchema["properties"]!.AsObject();

        // Check CEL validation on spec
        var xvals = specSchema["x-kubernetes-validations"]!.AsArray();
        Assert.Single(xvals);
        Assert.Equal("self.replicas >= 0", xvals[0]!.AsObject()["rule"]!.GetValue<string>());

        // Check types & constraints
        Assert.Equal("string", specProps["schedule"]!.AsObject()["type"]!.GetValue<string>());
        Assert.Equal(1, specProps["schedule"]!.AsObject()["minLength"]!.GetValue<int>());
        Assert.Equal(128, specProps["schedule"]!.AsObject()["maxLength"]!.GetValue<int>());

        Assert.Equal("integer", specProps["replicas"]!.AsObject()["type"]!.GetValue<string>());
        Assert.Equal("int32", specProps["replicas"]!.AsObject()["format"]!.GetValue<string>());
        Assert.Equal(0, specProps["replicas"]!.AsObject()["minimum"]!.GetValue<int>());
        Assert.Equal(10, specProps["replicas"]!.AsObject()["maximum"]!.GetValue<int>());
        Assert.True(specProps["replicas"]!.AsObject()["exclusiveMaximum"]!.GetValue<bool>());
        Assert.Equal(1, specProps["replicas"]!.AsObject()["default"]!.GetValue<int>());

        Assert.Equal("int64", specProps["timeoutSeconds"]!.AsObject()["format"]!.GetValue<string>());
        Assert.Equal("number", specProps["cpuWeight"]!.AsObject()["type"]!.GetValue<string>());
        Assert.Equal("boolean", specProps["suspend"]!.AsObject()["type"]!.GetValue<string>());
        Assert.Equal("date-time", specProps["lastScheduledAt"]!.AsObject()["format"]!.GetValue<string>());
        Assert.Equal("uuid", specProps["correlationId"]!.AsObject()["format"]!.GetValue<string>());
        Assert.Equal("byte", specProps["payload"]!.AsObject()["format"]!.GetValue<string>());

        var policyEnum = specProps["policy"]!.AsObject()["enum"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal(["Allow", "Forbid", "Replace"], policyEnum);

        Assert.Equal("array", specProps["args"]!.AsObject()["type"]!.GetValue<string>());
        Assert.Equal("set", specProps["args"]!.AsObject()["x-kubernetes-list-type"]!.GetValue<string>());
        Assert.True(specProps["args"]!.AsObject()["uniqueItems"]!.GetValue<bool>());

        Assert.Equal("object", specProps["env"]!.AsObject()["type"]!.GetValue<string>());
        Assert.Equal("granular", specProps["env"]!.AsObject()["x-kubernetes-map-type"]!.GetValue<string>());
        Assert.Equal("string", specProps["env"]!.AsObject()["additionalProperties"]!.AsObject()["type"]!.GetValue<string>());

        Assert.True(specProps["targetPort"]!.AsObject()["x-kubernetes-int-or-string"]!.GetValue<bool>());
        Assert.False(specProps["targetPort"]!.AsObject().ContainsKey("type"));
        Assert.True(specProps["memoryLimit"]!.AsObject()["x-kubernetes-int-or-string"]!.GetValue<bool>());
        Assert.NotNull(specProps["memoryLimit"]!.AsObject()["pattern"]);
        Assert.True(specProps["rawConfig"]!.AsObject()["x-kubernetes-preserve-unknown-fields"]!.GetValue<bool>());
        Assert.False(specProps["rawConfig"]!.AsObject().ContainsKey("type"));
        Assert.True(specProps["embeddedObj"]!.AsObject()["x-kubernetes-preserve-unknown-fields"]!.GetValue<bool>());

        Assert.True(specProps.ContainsKey("custom_tag"));
        Assert.True(specProps["custom_tag"]!.AsObject()["nullable"]!.GetValue<bool>());
        Assert.False(specProps.ContainsKey("internalOnly")); // JsonIgnore skipped

        // Check required list: non-nullable properties without defaults are required; defaulted/optional/nullable are not
        var reqList = specSchema["required"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains("schedule", reqList);
        Assert.Contains("timeoutSeconds", reqList);
        Assert.DoesNotContain("replicas", reqList);
        Assert.DoesNotContain("custom_tag", reqList);
        Assert.DoesNotContain("args", reqList);
    }

    [Fact]
    public void Generate_ClusterScopeAndCommentOnlyCrd()
    {
        const string source = """
            using KubeMachinery.Schema;

            namespace Cluster.Api.V1;

            // +kubebuilder:object:root=true
            // +kubebuilder:resource:group=platform.example.com,version=v1,scope=Cluster,path=tenants,singular=tenant
            public partial class Tenant : CustomResource<TenantSpec>
            {
            }

            public partial class TenantSpec
            {
                public string DisplayName { get; set; } = string.Empty;
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/Tenant.cs"] = source
        });

        var crds = new CrdGenerator(new CrdGeneratorOptions { AllowDangerousTypes = true }).Generate(loaded);
        Assert.Single(crds);
        Assert.Equal("platform.example.com_tenants.yaml", crds[0].FileName);

        var parsed = UnstructuredObject.FromYaml(crds[0].YamlContent);
        Assert.Equal("Cluster", parsed.GetNestedString("spec", "scope"));
        Assert.Equal("tenants.platform.example.com", parsed.Name);
        Assert.True(parsed.GetNestedArray("spec", "versions")![0]!.AsObject()["storage"]!.GetValue<bool>());
    }

    [Fact]
    public void Generate_HandlesSelfReferentialTypesAndMaxDescLen()
    {
        const string source = """
            using System.Collections.Generic;
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace Tree.Api.V1;

            /// <summary>
            /// First sentence of description. Second sentence that is very long and should be truncated.
            /// </summary>
            [KubebuilderObject(Root = true)]
            [KubebuilderResource(Group = "tree.example.com", Version = "v1")]
            public partial class TreeNode : CustomResource<TreeNodeSpec>
            {
            }

            public partial class TreeNodeSpec
            {
                public string Name { get; set; } = string.Empty;
                public List<TreeNodeSpec>? Children { get; set; }
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/TreeNode.cs"] = source
        });

        var crds = new CrdGenerator(new CrdGeneratorOptions { MaxDescLen = 40 }).Generate(loaded);
        Assert.Single(crds);

        var parsed = UnstructuredObject.FromYaml(crds[0].YamlContent);
        var rootSchema = parsed.GetNestedArray("spec", "versions")![0]!.AsObject()["schema"]!.AsObject()["openAPIV3Schema"]!.AsObject();
        Assert.Equal("First sentence of description.", rootSchema["description"]!.GetValue<string>());

        var childrenItems = rootSchema["properties"]!.AsObject()["spec"]!.AsObject()["properties"]!.AsObject()["children"]!.AsObject()["items"]!.AsObject();
        Assert.True(childrenItems["x-kubernetes-preserve-unknown-fields"]!.GetValue<bool>());

        // MaxDescLen also applies to apiVersion and kind descriptions using upstream desc_visitor.go word-boundary "..." truncation
        var apiVerDesc = rootSchema["properties"]!.AsObject()["apiVersion"]!.AsObject()["description"]!.GetValue<string>();
        Assert.Equal("APIVersion defines the versioned schema...", apiVerDesc);
    }

    [Fact]
    public void Generate_EnforcesStorageValidationScopeGroupDuplicateAndKubeVersionOrdering()
    {
        // 1. Duplicate storage version -> error
        var dupStorage = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/V1.cs"] = """
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace A.V1;
                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "a.io", Version = "v1")]
                [KubebuilderStorageVersion]
                public partial class Widget : CustomResource {}
                """,
            ["/w/V2.cs"] = """
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace A.V2;
                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "a.io", Version = "v2")]
                [KubebuilderStorageVersion]
                public partial class Widget : CustomResource {}
                """
        });
        Assert.Throws<InvalidOperationException>(() => new CrdGenerator().Generate(dupStorage));

        // 2. Missing storage version on multi-version CRD -> error
        var missingStorage = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/V1Alpha1.cs"] = """
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace A.V1Alpha1;
                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "a.io", Version = "v1alpha1")]
                public partial class Widget : CustomResource {}
                """,
            ["/w/V1.cs"] = """
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace A.V1;
                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "a.io", Version = "v1")]
                public partial class Widget : CustomResource {}
                """
        });
        Assert.Throws<InvalidOperationException>(() => new CrdGenerator().Generate(missingStorage));

        // 3. Conflicting Scope across versions -> error
        var conflictingScope = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/V1.cs"] = """
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace A.V1;
                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "a.io", Version = "v1", Scope = ResourceScope.Cluster)]
                [KubebuilderStorageVersion]
                public partial class Widget : CustomResource {}
                """,
            ["/w/V2.cs"] = """
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace A.V2;
                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "a.io", Version = "v2", Scope = ResourceScope.Namespaced)]
                public partial class Widget : CustomResource {}
                """
        });
        Assert.Throws<InvalidOperationException>(() => new CrdGenerator().Generate(conflictingScope));

        // 4. Empty group -> error
        var emptyGroup = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/V1.cs"] = """
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace A.V1;
                [KubebuilderObject(Root = true)]
                public partial class Widget : CustomResource {}
                """
        });
        Assert.Throws<InvalidOperationException>(() => new CrdGenerator().Generate(emptyGroup));

        // 5. All versions unserved -> error
        var allUnserved = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/V1.cs"] = """
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace A.V1;
                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "a.io", Version = "v1")]
                [KubebuilderUnservedVersion]
                public partial class Widget : CustomResource {}
                """
        });
        Assert.Throws<InvalidOperationException>(() => new CrdGenerator().Generate(allUnserved));

        // 6. K8s version ordering + primary (storage) plural/singular preference
        var multiOrder = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/V2.cs"] = """
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace A.V2;
                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "a.io", Version = "v2", Plural = "v2widgets", Singular = "v2widget")]
                [KubebuilderStorageVersion]
                public partial class Widget : CustomResource {}
                """,
            ["/w/V1.cs"] = """
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace A.V1;
                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "a.io", Version = "v1", Plural = "v1widgets", Singular = "v1widget")]
                public partial class Widget : CustomResource {}
                """,
            ["/w/V1Beta1.cs"] = """
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace A.V1Beta1;
                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "a.io", Version = "v1beta1")]
                public partial class Widget : CustomResource {}
                """,
            ["/w/V1Alpha1.cs"] = """
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace A.V1Alpha1;
                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "a.io", Version = "v1alpha1")]
                public partial class Widget : CustomResource {}
                """,
            ["/w/V2Alpha1.cs"] = """
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace A.V2Alpha1;
                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "a.io", Version = "v2alpha1")]
                public partial class Widget : CustomResource {}
                """
        });

        var crd = Assert.Single(new CrdGenerator().Generate(multiOrder));
        var parsed = UnstructuredObject.FromYaml(crd.YamlContent);
        var versionNames = parsed.GetNestedArray("spec", "versions")!
            .Select(v => v!.AsObject()["name"]!.GetValue<string>())
            .ToList();
        Assert.Equal(["v1alpha1", "v1beta1", "v1", "v2alpha1", "v2"], versionNames);
        // Primary storage version (v2) plural/singular must win over earlier versions
        Assert.Equal("v2widgets", parsed.GetNestedString("spec", "names", "plural"));
        Assert.Equal("v2widget", parsed.GetNestedString("spec", "names", "singular"));
    }

    [Fact]
    public void SchemaBuilder_StructuralSchemaEdgeCasesAndNrtObliviousAndNonStringDictionaries()
    {
        const string source = """
            using System.ComponentModel.DataAnnotations;
            using System.Text.Json;
            using System.Text.Json.Nodes;
            using System.Text.Json.Serialization;
            using k8s.Models;
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace Edge.Api.V1;

            public enum SpeedMode
            {
                [JsonStringEnumMemberName("fast-mode")]
                FastMode,
                SlowMode
            }

            public interface IBaseConfig
            {
                string BaseKey { get; set; }
            }

            [JsonPolymorphic]
            [JsonDerivedType(typeof(DerivedConfigImpl), "impl")]
            public interface IDerivedConfig : IBaseConfig
            {
                int DerivedVal { get; set; }
            }

            public class DerivedConfigImpl : IDerivedConfig
            {
                public string BaseKey { get; set; } = string.Empty;
                public int DerivedVal { get; set; }
            }

            [KubebuilderValidation(IntOrString = true)]
            public partial class CustomIntOrStr
            {
                public string? Value { get; set; }
            }

            [KubebuilderObject(Root = true)]
            [KubebuilderResource(Group = "edge.example.com", Version = "v1")]
            public partial class EdgeResource : CustomResource<EdgeSpec>
            {
            }

            public partial class EdgeSpec
            {
                public V1ObjectMeta? NestedMeta { get; set; }
                public CustomIntOrStr? CustomPort { get; set; }

                [KubebuilderValidation(PreserveUnknownFields = true)]
                public Dictionary<string, string>? OpenMap { get; set; }

                public Dictionary<SpeedMode, int>? EnumKeyMap { get; set; }
                public JsonElement ArbitraryElement { get; set; }
                public JsonNode? ArbitraryNode { get; set; }

                [KubebuilderValidation(Schemaless = true)]
                public EdgeSub? SchemalessField { get; set; }

                // +kubebuilder:validation:Type=string
                public DateTime OverriddenDate { get; set; }

                // +kubebuilder:validation:Type=string
                public List<string>? OverriddenList { get; set; }

                public uint Unsigned32 { get; set; }
                public ulong Unsigned64 { get; set; }

                [KubebuilderDefault(SpeedMode.FastMode)]
                public SpeedMode Speed { get; set; } = SpeedMode.FastMode;

                public IDerivedConfig? Config { get; set; }

                public string ComputedOnly => "computed";

                [JsonInclude]
                public string IncludedReadOnly { get; } = "included";

                [KubebuilderValidation(Required = false)]
                public string ExplicitlyOptional { get; set; } = string.Empty;

                [KubebuilderValidation(Minimum = long.MaxValue)]
                public double HugeMin { get; set; }
            }

            public partial class EdgeSub
            {
                public string Inner { get; set; } = string.Empty;
            }

            #nullable disable
            public partial class ObliviousSpec
            {
                public string UnannotatedRef { get; set; }
                [Required]
                public string ExplicitlyRequiredRef { get; set; }
            }
            #nullable restore

            [KubebuilderObject(Root = true)]
            [KubebuilderResource(Group = "edge.example.com", Version = "v1")]
            public partial class ObliviousResource : CustomResource<ObliviousSpec>
            {
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/Edge.cs"] = source
        });

        var crds = new CrdGenerator(new CrdGeneratorOptions { AllowDangerousTypes = true }).Generate(loaded);
        var edgeCrd = crds.Single(c => c.Kind == "EdgeResource");
        var edgeDoc = UnstructuredObject.FromYaml(edgeCrd.YamlContent);
        var rootProps = edgeDoc.GetNestedArray("spec", "versions")![0]!.AsObject()["schema"]!.AsObject()["openAPIV3Schema"]!.AsObject()["properties"]!.AsObject();

        // Top-level metadata keeps strictly { type: object }
        var rootMeta = rootProps["metadata"]!.AsObject();
        Assert.Equal("object", rootMeta["type"]!.GetValue<string>());
        Assert.False(rootMeta.ContainsKey("x-kubernetes-preserve-unknown-fields"));

        var specSchema = rootProps["spec"]!.AsObject();
        var specProps = specSchema["properties"]!.AsObject();

        // Nested V1ObjectMeta emits type: object + x-kubernetes-preserve-unknown-fields: true
        var nestedMeta = specProps["nestedMeta"]!.AsObject();
        Assert.Equal("object", nestedMeta["type"]!.GetValue<string>());
        Assert.True(nestedMeta["x-kubernetes-preserve-unknown-fields"]!.GetValue<bool>());

        // IntOrString type emits x-kubernetes-int-or-string WITHOUT type
        var customPort = specProps["customPort"]!.AsObject();
        Assert.True(customPort["x-kubernetes-int-or-string"]!.GetValue<bool>());
        Assert.False(customPort.ContainsKey("type"));

        // PreserveUnknownFields on dictionary removes additionalProperties
        var openMap = specProps["openMap"]!.AsObject();
        Assert.True(openMap["x-kubernetes-preserve-unknown-fields"]!.GetValue<bool>());
        Assert.False(openMap.ContainsKey("additionalProperties"));

        // Non-string enum-keyed dictionaries emit type: object + additionalProperties
        var enumKeyMap = specProps["enumKeyMap"]!.AsObject();
        Assert.Equal("object", enumKeyMap["type"]!.GetValue<string>());
        Assert.Equal("integer", enumKeyMap["additionalProperties"]!.AsObject()["type"]!.GetValue<string>());

        // Arbitrary JSON types + Schemaless omit `type`
        Assert.True(specProps["arbitraryElement"]!.AsObject()["x-kubernetes-preserve-unknown-fields"]!.GetValue<bool>());
        Assert.False(specProps["arbitraryElement"]!.AsObject().ContainsKey("type"));
        Assert.True(specProps["arbitraryNode"]!.AsObject()["x-kubernetes-preserve-unknown-fields"]!.GetValue<bool>());
        Assert.False(specProps["arbitraryNode"]!.AsObject().ContainsKey("type"));
        Assert.True(specProps["schemalessField"]!.AsObject()["x-kubernetes-preserve-unknown-fields"]!.GetValue<bool>());
        Assert.False(specProps["schemalessField"]!.AsObject().ContainsKey("type"));

        // Type override clears stale format / items
        var overriddenDate = specProps["overriddenDate"]!.AsObject();
        Assert.Equal("string", overriddenDate["type"]!.GetValue<string>());
        Assert.False(overriddenDate.ContainsKey("format"));
        var overriddenList = specProps["overriddenList"]!.AsObject();
        Assert.Equal("string", overriddenList["type"]!.GetValue<string>());
        Assert.False(overriddenList.ContainsKey("items"));

        // uint/ulong do NOT emit signed int32/int64 overflow format
        Assert.Equal("integer", specProps["unsigned32"]!.AsObject()["type"]!.GetValue<string>());
        Assert.False(specProps["unsigned32"]!.AsObject().ContainsKey("format"));
        Assert.Equal("integer", specProps["unsigned64"]!.AsObject()["type"]!.GetValue<string>());
        Assert.False(specProps["unsigned64"]!.AsObject().ContainsKey("format"));

        // [JsonStringEnumMemberName] honored on BOTH enum values and default
        var speedSchema = specProps["speed"]!.AsObject();
        Assert.Equal("fast-mode", speedSchema["default"]!.GetValue<string>());
        Assert.Contains("fast-mode", speedSchema["enum"]!.AsArray().Select(n => n!.GetValue<string>()));

        // Interface inheritance via AllInterfaces
        var configProps = specProps["config"]!.AsObject()["properties"]!.AsObject();
        Assert.True(configProps.ContainsKey("baseKey"));
        Assert.True(configProps.ContainsKey("derivedVal"));

        // Getter-only computed property excluded; [JsonInclude] included
        Assert.False(specProps.ContainsKey("computedOnly"));
        Assert.True(specProps.ContainsKey("includedReadOnly"));

        // Required = false override respected
        var req = specSchema["required"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.DoesNotContain("explicitlyOptional", req);
        Assert.DoesNotContain("computedOnly", req);

        // NormalizeNumber must not overflow long.MaxValue to negative
        var hugeMin = specProps["hugeMin"]!.AsObject()["minimum"]!.GetValue<double>();
        Assert.True(hugeMin > 0);

        // NRT-oblivious (#nullable disable) reference types are optional unless explicitly [Required]
        var obliviousCrd = crds.Single(c => c.Kind == "ObliviousResource");
        var obliviousDoc = UnstructuredObject.FromYaml(obliviousCrd.YamlContent);
        var obliviousSpec = obliviousDoc.GetNestedArray("spec", "versions")![0]!.AsObject()["schema"]!.AsObject()["openAPIV3Schema"]!.AsObject()["properties"]!.AsObject()["spec"]!.AsObject();
        var obliviousReq = obliviousSpec["required"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.DoesNotContain("unannotatedRef", obliviousReq);
        Assert.Contains("explicitlyRequiredRef", obliviousReq);
    }
}
