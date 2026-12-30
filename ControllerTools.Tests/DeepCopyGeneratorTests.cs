using System.Runtime.Loader;
using ControllerTools.DeepCopy;
using ControllerTools.Loader;
using k8s.Models;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace ControllerTools.Tests;

public sealed class DeepCopyGeneratorTests
{
    [Fact]
    public void Generate_CompilesCleanlyWithZeroErrorsAndWarningsAndDeepCopiesAtRuntime()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Text.Json;
            using System.Text.Json.Nodes;
            using k8s.Models;
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace Sample.Api.V1;

            [KubebuilderObject(Root = true, GenerateDeepCopy = true)]
            public partial class AppService : CustomResource<AppServiceSpec, AppServiceStatus>
            {
            }

            public partial class AppServiceSpec
            {
                public string Image { get; set; } = string.Empty;
                public int Replicas { get; set; }
                public List<string> Args { get; set; } = [];
                public string[]? Tags { get; set; }
                public Dictionary<string, string> Env { get; set; } = new();
                public List<PortSpec> Ports { get; set; } = [];
                public Dictionary<string, PortSpec>? NamedPorts { get; set; }
                public byte[]? SecretKey { get; set; }
                public JsonElement? RawData { get; set; }
                public JsonObject? ExtraJson { get; set; }
                public UnstructuredObject? Template { get; set; }
                public PortSpec? PrimaryPort { get; set; }
                public EndpointInfo Endpoint { get; set; }
            }

            public partial class PortSpec
            {
                public string Name { get; set; } = string.Empty;
                public int Port { get; set; }
            }

            public partial struct EndpointInfo
            {
                public string Host { get; set; }
                public List<string>? Aliases { get; set; }
            }

            public partial class AppServiceStatus
            {
                public int ReadyReplicas { get; set; }
                public List<V1Condition> Conditions { get; set; } = [];
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/AppService.cs"] = source
        });

        var generator = new DeepCopyGenerator(new DeepCopyGeneratorOptions
        {
            HeaderText = "// Copyright YEAR Example Inc.",
            Year = "2026"
        });

        var files = generator.Generate(loaded);
        Assert.Single(files);
        var generated = files[0];

        Assert.Equal("/workspace/Api/V1", generated.DirectoryPath);
        Assert.Equal("DeepCopy.g.cs", generated.FileName);
        Assert.Contains("// Copyright 2026 Example Inc.", generated.Content);
        Assert.Contains("AppService", generated.GeneratedTypeNames.Select(n => n.Split('.').Last()));
        Assert.Contains("AppServiceSpec", generated.GeneratedTypeNames.Select(n => n.Split('.').Last()));
        Assert.Contains("PortSpec", generated.GeneratedTypeNames.Select(n => n.Split('.').Last()));
        Assert.Contains("EndpointInfo", generated.GeneratedTypeNames.Select(n => n.Split('.').Last()));
        Assert.Contains("AppServiceStatus", generated.GeneratedTypeNames.Select(n => n.Split('.').Last()));

        // Compile BOTH the original source AND the generated DeepCopy.g.cs via Roslyn + STJ source generator
        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        var trees = new[]
        {
            CSharpSyntaxTree.ParseText(source, parseOpts, path: "/workspace/Api/V1/AppService.cs"),
            CSharpSyntaxTree.ParseText(generated.Content, parseOpts, path: generated.FullOutputPath)
        };

        using var compiled = GeneratedCode.CompileWithStjGenerator("DeepCopyRuntimeTest_" + Guid.NewGuid().ToString("N"), trees);
        var peStream = compiled;

        // Execute the compiled DeepCopy at runtime to verify true deep-copy isolation!
        peStream.Position = 0;
        var alc = new AssemblyLoadContext("DeepCopyTestAlc", isCollectible: true);
        try
        {
            var asm = alc.LoadFromStream(peStream);
            var appType = asm.GetType("Sample.Api.V1.AppService")!;
            var portType = asm.GetType("Sample.Api.V1.PortSpec")!;

            dynamic original = Activator.CreateInstance(appType)!;
            original.ApiVersion = "sample.io/v1";
            original.Kind = "AppService";
            original.Metadata.Name = "demo";
            original.Metadata.Labels = new Dictionary<string, string> { ["app"] = "demo" };
            original.Spec.Image = "nginx:1.25";
            original.Spec.Replicas = 3;
            original.Spec.Args.Add("--verbose");
            original.Spec.Tags = new[] { "v1" };
            original.Spec.Env["MODE"] = "prod";

            dynamic p1 = Activator.CreateInstance(portType)!;
            p1.Name = "http";
            p1.Port = 80;
            original.Spec.Ports.Add(p1);
            original.Spec.PrimaryPort = p1;

            dynamic copy = original.DeepCopy();
            object copyObj = original.DeepCopyObject();

            Assert.NotNull(copy);
            Assert.NotNull(copyObj);
            Assert.NotSame(original, copy);
            Assert.Equal("demo", (string)copy.Metadata.Name);
            Assert.Equal("nginx:1.25", (string)copy.Spec.Image);
            Assert.Equal(3, (int)copy.Spec.Replicas);

            // Mutate copy and prove original is unaffected!
            copy.Metadata.Labels["app"] = "mutated";
            copy.Spec.Args[0] = "--changed";
            copy.Spec.Tags[0] = "v2";
            copy.Spec.Env["MODE"] = "dev";
            copy.Spec.Ports[0].Port = 8080;
            copy.Spec.PrimaryPort.Name = "https";

            Assert.Equal("demo", (string)original.Metadata.Labels["app"]);
            Assert.Equal("--verbose", (string)original.Spec.Args[0]);
            Assert.Equal("v1", (string)original.Spec.Tags[0]);
            Assert.Equal("prod", (string)original.Spec.Env["MODE"]);
            Assert.Equal(80, (int)original.Spec.Ports[0].Port);
            Assert.Equal("http", (string)original.Spec.PrimaryPort.Name);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void Generate_HandlesRequiredPropertiesCleanly()
    {
        const string source = """
            using KubeMachinery.Annotations;

            namespace Req.Api.V1;

            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class RequiredModel
            {
                public required string Name { get; set; }
                public required int[] Values { get; set; }
                public string? Description { get; set; }
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/RequiredModel.cs"] = source
        });

        var files = new DeepCopyGenerator().Generate(loaded);
        Assert.Single(files);

        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        using var _ = GeneratedCode.CompileWithStjGenerator(
            "RequiredDeepCopyTest_" + Guid.NewGuid().ToString("N"),
            [
                CSharpSyntaxTree.ParseText(source, parseOpts, path: "/workspace/Api/V1/RequiredModel.cs"),
                CSharpSyntaxTree.ParseText(files[0].Content, parseOpts, path: files[0].FullOutputPath)
            ]);
    }

    [Fact]
    public void Generate_CompilesAndDeepCopiesJaggedArraysNestedDictsReadonlyStructInheritanceAndPositionalRecord()
    {
        const string source = """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace Complex.Api.V1;

            public interface IPlugin : IDeepCopyable
            {
                string Id { get; }
            }

            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class BaseModel
            {
                public string BaseName { get; set; } = string.Empty;
                public string[][]? JaggedStrings { get; set; }
                public int[][]? JaggedInts { get; set; }
                public int[,]? Matrix2D { get; set; }
                public Dictionary<string, Dictionary<string, List<string>>>? NestedDict { get; set; }
                public List<List<int>>? NestedList { get; set; }
                public IPlugin? Plugin { get; set; }
            }

            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class DerivedModel : BaseModel
            {
                public List<string> ExtraTags { get; set; } = [];
                public ReadonlyEndpoint Endpoint { get; set; }
                public PositionalConfig? Config { get; set; }
            }

            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public readonly partial struct ReadonlyEndpoint
            {
                public string Host { get; init; }
                public List<string>? Aliases { get; init; }
            }

            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial record PositionalConfig(string Name, List<string> Tags);
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/Complex.cs"] = source
        });

        var files = new DeepCopyGenerator().Generate(loaded);
        Assert.Single(files);
        var generated = files[0];

        Assert.Contains("readonly partial struct ReadonlyEndpoint", generated.Content);
        Assert.Contains("public virtual object DeepCopyObject()", generated.Content);
        Assert.Contains("public override object DeepCopyObject()", generated.Content);
        Assert.Contains("public new DerivedModel DeepCopy()", generated.Content);
        Assert.DoesNotContain("KubeJsonSerializer.Deserialize<global::Complex.Api.V1.IPlugin>", generated.Content);

        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        using var peStream = GeneratedCode.CompileWithStjGenerator(
            "ComplexDeepCopyTest_" + Guid.NewGuid().ToString("N"),
            [
                CSharpSyntaxTree.ParseText(source, parseOpts, path: "/workspace/Api/V1/Complex.cs"),
                CSharpSyntaxTree.ParseText(generated.Content, parseOpts, path: generated.FullOutputPath)
            ],
            includeImplicitGlobalUsings: true);

        // Execute compiled DeepCopy at runtime to verify deep isolation & polymorphic DeepCopyObject!
        peStream.Position = 0;
        var alc = new AssemblyLoadContext("ComplexDeepCopyAlc", isCollectible: true);
        try
        {
            var asm = alc.LoadFromStream(peStream);
            var derivedType = asm.GetType("Complex.Api.V1.DerivedModel")!;
            var endpointType = asm.GetType("Complex.Api.V1.ReadonlyEndpoint")!;
            var configType = asm.GetType("Complex.Api.V1.PositionalConfig")!;

            dynamic original = Activator.CreateInstance(derivedType)!;
            original.BaseName = "base";
            original.JaggedStrings = new[] { new[] { "a", "b" } };
            original.JaggedInts = new[] { new[] { 1, 2 } };
            original.Matrix2D = new[,] { { 10, 20 }, { 30, 40 } };
            original.NestedDict = new Dictionary<string, Dictionary<string, List<string>>>
            {
                ["outer"] = new Dictionary<string, List<string>> { ["inner"] = ["val1"] }
            };
            original.NestedList = new List<List<int>> { new() { 7, 8 } };
            original.ExtraTags = new List<string> { "t1" };

            var ep = Activator.CreateInstance(endpointType)!;
            endpointType.GetProperty("Host")!.SetValue(ep, "localhost");
            endpointType.GetProperty("Aliases")!.SetValue(ep, new List<string> { "local" });
            derivedType.GetProperty("Endpoint")!.SetValue(original, ep);

            dynamic cfg = Activator.CreateInstance(configType, "cfg1", new List<string> { "r1" })!;
            original.Config = cfg;

            // Polymorphic DeepCopyObject via BaseModel reference must preserve DerivedModel (no slicing)
            object polyCopy = ((KubeMachinery.Schema.IDeepCopyable)original).DeepCopyObject();
            Assert.Equal(derivedType, polyCopy.GetType());

            dynamic copy = original.DeepCopy();
            copy.JaggedStrings[0][0] = "mutated";
            copy.JaggedInts[0][0] = 999;
            copy.Matrix2D[0, 0] = 999;
            copy.NestedDict["outer"]["inner"][0] = "mutated";
            copy.NestedList[0][0] = 999;
            copy.ExtraTags[0] = "mutated";
            copy.Endpoint.Aliases[0] = "mutated";
            copy.Config.Tags[0] = "mutated";

            Assert.Equal("a", (string)original.JaggedStrings[0][0]);
            Assert.Equal(1, (int)original.JaggedInts[0][0]);
            Assert.Equal(10, (int)original.Matrix2D[0, 0]);
            Assert.Equal("val1", (string)original.NestedDict["outer"]["inner"][0]);
            Assert.Equal(7, (int)original.NestedList[0][0]);
            Assert.Equal("t1", (string)original.ExtraTags[0]);
            Assert.Equal("local", (string)original.Endpoint.Aliases[0]);
            Assert.Equal("r1", (string)original.Config.Tags[0]);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void Generate_EmitsDirectKubeDeepCopyHelperCallsAndAotJsonContextWithRuntimeSerialization()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using k8s.Models;
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace AotSample.Api.V1;

            public enum CacheMode
            {
                Standalone,
                Cluster
            }

            [KubebuilderObject(Root = true, GenerateDeepCopy = true)]
            public partial class CacheCluster : CustomResource<CacheClusterSpec, CacheClusterStatus>
            {
            }

            public partial class CacheClusterSpec
            {
                public CacheMode Mode { get; set; } = CacheMode.Standalone;
                public IntOrString Port { get; set; } = 6379;
                public IntOrString? MetricsPort { get; set; }
                public ResourceQuantity MemoryLimit { get; set; } = new("512Mi");
                public Dictionary<string, ResourceQuantity> Requests { get; set; } = new();
                public V1OwnerReference? PrimaryOwner { get; set; }
                public V1OwnerReference[]? ExtraOwners { get; set; }
                public List<V1ManagedFieldsEntry> ManagedEntries { get; set; } = [];
                public V1LabelSelector? PodSelector { get; set; }
                public V1Toleration? Toleration { get; set; }
                public InitKubeRecord? RecordHolder { get; set; }
            }

            public partial record InitKubeRecord(
                V1ObjectMeta Meta,
                V1Condition? Condition,
                List<V1OwnerReference> Owners,
                V1ManagedFieldsEntry[] ManagedFields,
                IntOrString Port,
                ResourceQuantity? Limit);

            public partial class CacheClusterStatus
            {
                public List<V1Condition> Conditions { get; set; } = [];
                public V1ObjectMeta? SnapshotMeta { get; set; }
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/CacheCluster.cs"] = source
        });

        var files = new DeepCopyGenerator().Generate(loaded);
        Assert.Single(files);
        var content = files[0].Content;

        // 1. Direct KubeDeepCopyHelper.DeepCopy(...) calls for all 6 supported KubernetesClient types (zero JSON round-tripping for them)
        Assert.Contains("global::KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(this.Metadata)", content);
        Assert.Contains("global::KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(this.Port)", content);
        Assert.Contains("global::KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(this.MetricsPort)", content);
        Assert.Contains("global::KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(this.MemoryLimit)", content);
        Assert.Contains("global::KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(this.PrimaryOwner)", content);
        Assert.Contains("global::KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(this.SnapshotMeta)", content);
        Assert.Contains("global::KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(item", content);
        Assert.Contains("global::KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(kv", content);

        Assert.DoesNotContain("KubeJsonSerializer.Deserialize<global::k8s.Models.V1ObjectMeta>", content);
        Assert.DoesNotContain("KubeJsonSerializer.Deserialize<global::k8s.Models.V1Condition>", content);
        Assert.DoesNotContain("KubeJsonSerializer.Deserialize<global::k8s.Models.V1OwnerReference>", content);
        Assert.DoesNotContain("KubeJsonSerializer.Deserialize<global::k8s.Models.V1ManagedFieldsEntry>", content);
        Assert.DoesNotContain("KubeJsonSerializer.Deserialize<global::k8s.Models.IntOrString>", content);
        Assert.DoesNotContain("KubeJsonSerializer.Deserialize<global::k8s.Models.ResourceQuantity>", content);
        Assert.Contains("global::KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(this.PodSelector)", content);
        Assert.DoesNotContain("KubeJsonSerializer.Deserialize<global::k8s.Models.V1LabelSelector>", content);

        // External non-helper concrete type (V1Toleration) still uses JSON DeepCopy fallback AND is registered in JsonSerializerContext
        Assert.Contains("KubeJsonSerializer.Deserialize<global::k8s.Models.V1Toleration>", content);

        // 2. Generated JsonSerializerContext + [JsonSerializable] attributes + [ModuleInitializer]
        Assert.Contains("internal sealed partial class AotSampleApiV1JsonSerializerContext : global::System.Text.Json.Serialization.JsonSerializerContext", content);
        Assert.Contains("[global::System.Text.Json.Serialization.JsonSerializable(typeof(global::AotSample.Api.V1.CacheCluster))]", content);
        Assert.Contains("[global::System.Text.Json.Serialization.JsonSerializable(typeof(global::KubeMachinery.Schema.CustomResourceList<global::AotSample.Api.V1.CacheCluster>))]", content);
        Assert.Contains("[global::System.Text.Json.Serialization.JsonSerializable(typeof(global::AotSample.Api.V1.CacheClusterSpec))]", content);
        Assert.Contains("[global::System.Text.Json.Serialization.JsonSerializable(typeof(global::AotSample.Api.V1.CacheClusterStatus))]", content);
        Assert.Contains("[global::System.Text.Json.Serialization.JsonSerializable(typeof(global::AotSample.Api.V1.CacheMode))]", content);
        Assert.Contains("[global::System.Text.Json.Serialization.JsonSerializable(typeof(global::AotSample.Api.V1.InitKubeRecord))]", content);
        Assert.Contains("[global::System.Text.Json.Serialization.JsonSerializable(typeof(global::k8s.Models.V1LabelSelector))]", content);
        Assert.Contains("[global::System.Text.Json.Serialization.JsonSerializable(typeof(global::k8s.Models.V1Toleration))]", content);
        Assert.Contains("[global::System.Text.Json.Serialization.JsonSerializable(typeof(global::k8s.Models.V1Condition))]", content);
        Assert.Contains("[global::System.Text.Json.Serialization.JsonSerializable(typeof(global::k8s.Models.IntOrString))]", content);
        Assert.Contains("[global::System.Text.Json.Serialization.JsonSerializable(typeof(global::k8s.Models.ResourceQuantity))]", content);
        Assert.Contains("internal static class AotSampleApiV1AotInitializer", content);
        Assert.Contains("[global::System.Runtime.CompilerServices.ModuleInitializer]", content);
        Assert.Contains("global::KubeMachinery.Serialization.KubeJsonSerializer.RegisterTypeInfoResolver(", content);
        Assert.Contains("AotSampleApiV1JsonSerializerContext.Default);", content);

        // 3. Compile with REAL STJ source generator -> 0 errors, 0 SYSLIB1xxx warnings
        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        using var peStream = GeneratedCode.CompileWithStjGenerator(
            "AotSampleRuntimeTest_" + Guid.NewGuid().ToString("N"),
            [
                CSharpSyntaxTree.ParseText(source, parseOpts, path: "/workspace/Api/V1/CacheCluster.cs"),
                CSharpSyntaxTree.ParseText(content, parseOpts, path: files[0].FullOutputPath)
            ]);

        // 4. Execute at runtime: ModuleInitializer registers the STJ context automatically, DeepCopy isolates all 6 K8s types,
        //    and KubeJsonSerializer round-trips both CacheCluster and CustomResourceList<CacheCluster>!
        var alc = new AssemblyLoadContext("AotSampleAlc", isCollectible: true);
        try
        {
            var asm = alc.LoadFromStream(peStream);
            var clusterType = asm.GetType("AotSample.Api.V1.CacheCluster", throwOnError: true)!;
            var listType = typeof(CustomResourceList<>).MakeGenericType(clusterType);

            dynamic original = Activator.CreateInstance(clusterType)!;
            original.ApiVersion = "cache.example.io/v1";
            original.Kind = "CacheCluster";
            original.Metadata = new V1ObjectMeta
            {
                Name = "redis-prod",
                NamespaceProperty = "default",
                Labels = new Dictionary<string, string> { ["tier"] = "cache" }
            };
            original.Spec.Port = (IntOrString)6379;
            original.Spec.MetricsPort = (IntOrString)"metrics";
            original.Spec.MemoryLimit = new ResourceQuantity("1Gi");
            original.Spec.Requests["cpu"] = new ResourceQuantity("250m");
            original.Spec.PrimaryOwner = new V1OwnerReference { Name = "parent", Kind = "App", ApiVersion = "v1", Uid = "u1" };
            original.Spec.ExtraOwners = new[] { new V1OwnerReference { Name = "extra", Kind = "App", ApiVersion = "v1", Uid = "u2" } };
            original.Spec.ManagedEntries.Add(new V1ManagedFieldsEntry { Manager = "controller", Operation = "Apply" });
            original.Spec.PodSelector = new V1LabelSelector { MatchLabels = new Dictionary<string, string> { ["app"] = "redis" } };
            original.Status = (dynamic)Activator.CreateInstance(asm.GetType("AotSample.Api.V1.CacheClusterStatus", throwOnError: true)!)!;
            original.Status.Conditions.Add(new V1Condition
            {
                Type = "Ready",
                Status = "True",
                Reason = "Running",
                LastTransitionTime = DateTime.UtcNow
            });

            // Verify ModuleInitializer registered both root CRD and CustomResourceList<T>
            Assert.True(KubeJsonSerializer.TryGetTypeInfo(clusterType, out _));
            Assert.True(KubeJsonSerializer.TryGetTypeInfo(listType, out _));

            // Round-trip CacheCluster via KubeJsonSerializer (zero reflection!)
            var json = KubeJsonSerializer.Serialize((object)original, clusterType);
            Assert.Contains("\"redis-prod\"", json);
            Assert.Contains("\"1Gi\"", json);
            var roundTripped = KubeJsonSerializer.Deserialize(json, clusterType);
            Assert.NotNull(roundTripped);
            Assert.Equal("redis-prod", (string)((dynamic)roundTripped!).Metadata.Name);

            // Round-trip CustomResourceList<CacheCluster> via KubeJsonSerializer
            dynamic list = Activator.CreateInstance(listType)!;
            list.ApiVersion = "cache.example.io/v1";
            list.Kind = "CacheClusterList";
            list.Items.Add(original);
            var listJson = KubeJsonSerializer.Serialize((object)list, listType);
            var roundTrippedList = KubeJsonSerializer.Deserialize(listJson, listType);
            Assert.NotNull(roundTrippedList);
            Assert.Equal(1, (int)((dynamic)roundTrippedList!).Items.Count);

            // DeepCopy isolation for all 6 KubeDeepCopyHelper types + V1LabelSelector fallback
            dynamic copy = original.DeepCopy();
            copy.Metadata.Labels["tier"] = "mutated";
            copy.Spec.PrimaryOwner.Name = "mutated";
            copy.Spec.ExtraOwners[0].Name = "mutated";
            copy.Spec.ManagedEntries[0].Manager = "mutated";
            copy.Spec.PodSelector.MatchLabels["app"] = "mutated";
            copy.Status.Conditions[0].Reason = "Mutated";

            Assert.Equal("cache", (string)original.Metadata.Labels["tier"]);
            Assert.Equal("parent", (string)original.Spec.PrimaryOwner.Name);
            Assert.Equal("extra", (string)original.Spec.ExtraOwners[0].Name);
            Assert.Equal("controller", (string)original.Spec.ManagedEntries[0].Manager);
            Assert.Equal("redis", (string)original.Spec.PodSelector.MatchLabels["app"]);
            Assert.Equal("Running", (string)original.Status.Conditions[0].Reason);
            Assert.Equal("6379", (string)copy.Spec.Port.Value);
            Assert.Equal("metrics", (string)copy.Spec.MetricsPort.Value);
            Assert.Equal("1Gi", copy.Spec.MemoryLimit.ToString());
            Assert.Equal("250m", copy.Spec.Requests["cpu"].ToString());
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void Generate_DisambiguatesDuplicateSimpleTypeNamesAndFiltersUnsafeTypesWithZeroStjWarnings()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace Alpha.Models
            {
                public class EndpointConfig
                {
                    public string Url { get; set; } = string.Empty;
                }
            }

            namespace Beta.Models
            {
                public class EndpointConfig
                {
                    public int TimeoutSeconds { get; set; }
                }
            }

            namespace Collision.Api.V1
            {
                [KubebuilderObject(Root = true, GenerateDeepCopy = true)]
                public partial class Gateway : CustomResource<GatewaySpec, GatewayStatus>
                {
                }

                public partial class GatewaySpec
                {
                    public Alpha.Models.EndpointConfig? Primary { get; set; }
                    public Beta.Models.EndpointConfig? Secondary { get; set; }
                    public Envelope<Alpha.Models.EndpointConfig>? Wrapped { get; set; }
                    public OuterA.Item? ItemA { get; set; }
                    public OuterB.Item? ItemB { get; set; }

                    [JsonExtensionData]
                    public Dictionary<string, object?>? ExtensionData { get; set; }

                    [JsonIgnore]
                    public Action? IgnoredCallback { get; set; }

                    private PrivateNested? _privateRef;
                    private PrivateNested? SecretRef { get => _privateRef; set => _privateRef = value; }

                    [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
                    private partial class PrivateNested
                    {
                        public string Hidden { get; set; } = string.Empty;
                    }

                    [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
                    protected partial class ProtectedNested
                    {
                        public string ProtectedValue { get; set; } = string.Empty;
                    }
                }

                public partial class GatewayStatus
                {
                    public string Phase { get; set; } = "Ready";
                }

                // Open generic: DeepCopy generated, but MUST NOT appear as open generic in [JsonSerializable]
                [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
                public partial class Envelope<T>
                {
                    public T? Value { get; set; }
                }

                public static class OuterA
                {
                    public class Item { public string A { get; set; } = string.Empty; }
                }

                public static class OuterB
                {
                    public class Item { public string B { get; set; } = string.Empty; }
                }
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/Gateway.cs"] = source
        });

        var files = new DeepCopyGenerator().Generate(loaded);
        Assert.Single(files);
        var content = files[0].Content;

        // Duplicate simple names MUST be disambiguated via TypeInfoPropertyName to avoid SYSLIB1031
        Assert.Contains("JsonSerializable(typeof(global::Alpha.Models.EndpointConfig), TypeInfoPropertyName = \"", content);
        Assert.Contains("JsonSerializable(typeof(global::Beta.Models.EndpointConfig), TypeInfoPropertyName = \"", content);
        Assert.Contains("JsonSerializable(typeof(global::Collision.Api.V1.OuterA.Item), TypeInfoPropertyName = \"", content);
        Assert.Contains("JsonSerializable(typeof(global::Collision.Api.V1.OuterB.Item), TypeInfoPropertyName = \"", content);

        // Closed generic Envelope<Alpha.Models.EndpointConfig> IS included, open generic Envelope<T> is NOT
        Assert.Contains("JsonSerializable(typeof(global::Collision.Api.V1.Envelope<global::Alpha.Models.EndpointConfig>))", content);
        Assert.DoesNotContain("JsonSerializable(typeof(global::Collision.Api.V1.Envelope<T>))", content);
        Assert.DoesNotContain("JsonSerializable(typeof(global::Collision.Api.V1.Envelope<>))", content);

        // Unsafe / inaccessible types MUST NOT appear in [JsonSerializable]
        Assert.DoesNotContain("JsonSerializable(typeof(object))", content);
        Assert.DoesNotContain("JsonSerializable(typeof(global::System.Object))", content);
        Assert.DoesNotContain("JsonSerializable(typeof(global::System.Action))", content);
        Assert.Contains("target._privateRef = this._privateRef?.DeepCopy()!;", content);
        Assert.DoesNotContain("PrivateNested))]", content);
        Assert.DoesNotContain("ProtectedNested))]", content);

        // Compile with REAL STJ source generator -> 0 errors, 0 SYSLIB1031 warnings!
        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        using var _ = GeneratedCode.CompileWithStjGenerator(
            "CollisionAotTest_" + Guid.NewGuid().ToString("N"),
            [
                CSharpSyntaxTree.ParseText(source, parseOpts, path: "/workspace/Api/V1/Gateway.cs"),
                CSharpSyntaxTree.ParseText(content, parseOpts, path: files[0].FullOutputPath)
            ]);
    }

    [Fact]
    public void Generate_MultiDirectorySameNamespaceCompilesCleanlyWithUniqueContexts()
    {
        const string sourceA = """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace Shared.Api.V1;

            [KubebuilderObject(Root = true, GenerateDeepCopy = true)]
            public partial class AlphaResource : CustomResource<AlphaSpec> { }

            public partial class AlphaSpec
            {
                public string Name { get; set; } = string.Empty;
            }
            """;

        const string sourceB = """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace Shared.Api.V1;

            [KubebuilderObject(Root = true, GenerateDeepCopy = true)]
            public partial class BetaResource : CustomResource<BetaSpec> { }

            public partial class BetaSpec
            {
                public int Count { get; set; }
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/Alpha/AlphaResource.cs"] = sourceA,
            ["/workspace/Api/V1/Beta/BetaResource.cs"] = sourceB
        });

        var files = new DeepCopyGenerator().Generate(loaded);
        Assert.Equal(2, files.Count);

        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        using var _ = GeneratedCode.CompileWithStjGenerator(
            "MultiDirSameNsTest_" + Guid.NewGuid().ToString("N"),
            [
                CSharpSyntaxTree.ParseText(sourceA, parseOpts, path: "/workspace/Api/V1/Alpha/AlphaResource.cs"),
                CSharpSyntaxTree.ParseText(sourceB, parseOpts, path: "/workspace/Api/V1/Beta/BetaResource.cs"),
                CSharpSyntaxTree.ParseText(files[0].Content, parseOpts, path: files[0].FullOutputPath),
                CSharpSyntaxTree.ParseText(files[1].Content, parseOpts, path: files[1].FullOutputPath)
            ]);
    }

    [Fact]
    public void Generate_DisambiguatesCollidingClosedCollectionsAndArraysWithZeroSyslib1031AndPassesRuntimeSerialization()
    {
        const string source = """
            using System.Collections.Generic;
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace A
            {
                public partial class Spec
                {
                    public string NameA { get; set; } = string.Empty;
                }

                public partial struct StructSpec
                {
                    public string TagA { get; set; }
                }
            }

            namespace B
            {
                public partial class Spec
                {
                    public int CodeB { get; set; }
                }

                public partial struct StructSpec
                {
                    public int CodeB { get; set; }
                }
            }

            namespace CollidingCollections.Api.V1
            {
                [KubebuilderObject(Root = true, GenerateDeepCopy = true)]
                public partial class MultiSpecResource : CustomResource<MultiSpecResourceSpec>
                {
                }

                public partial class MultiSpecResourceSpec
                {
                    public List<global::A.Spec> ListA { get; set; } = [];
                    public List<global::B.Spec> ListB { get; set; } = [];
                    public IList<global::A.Spec> IListA { get; set; } = [];
                    public IList<global::B.Spec> IListB { get; set; } = [];
                    public Dictionary<string, global::A.Spec> DictA { get; set; } = new();
                    public Dictionary<string, global::B.Spec> DictB { get; set; } = new();
                    public IDictionary<string, global::A.Spec> IDictA { get; set; } = new Dictionary<string, global::A.Spec>();
                    public IDictionary<string, global::B.Spec> IDictB { get; set; } = new Dictionary<string, global::B.Spec>();
                    public HashSet<global::A.Spec> SetA { get; set; } = [];
                    public HashSet<global::B.Spec> SetB { get; set; } = [];
                    public global::A.Spec[] ArrA { get; set; } = [];
                    public global::B.Spec[] ArrB { get; set; } = [];
                    public global::A.StructSpec? StructA { get; set; }
                    public global::B.StructSpec? StructB { get; set; }
                    public List<global::A.StructSpec?> ListStructA { get; set; } = [];
                    public List<global::B.StructSpec?> ListStructB { get; set; } = [];
                }
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/MultiSpecResource.cs"] = source
        });

        var files = new DeepCopyGenerator().Generate(loaded);
        Assert.Single(files);
        var content = files[0].Content;

        // Colliding collection & array metadata entries MUST get explicit unique TypeInfoPropertyName
        Assert.Contains("JsonSerializable(typeof(global::System.Collections.Generic.List<global::A.Spec>), TypeInfoPropertyName = \"", content);
        Assert.Contains("JsonSerializable(typeof(global::System.Collections.Generic.List<global::B.Spec>), TypeInfoPropertyName = \"", content);
        Assert.Contains("JsonSerializable(typeof(global::System.Collections.Generic.Dictionary<string, global::A.Spec>), TypeInfoPropertyName = \"", content);
        Assert.Contains("JsonSerializable(typeof(global::System.Collections.Generic.Dictionary<string, global::B.Spec>), TypeInfoPropertyName = \"", content);
        Assert.Contains("JsonSerializable(typeof(global::A.Spec[]), TypeInfoPropertyName = \"", content);
        Assert.Contains("JsonSerializable(typeof(global::B.Spec[]), TypeInfoPropertyName = \"", content);

        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        using var peStream = GeneratedCode.CompileWithStjGenerator(
            "CollidingCollectionsTest_" + Guid.NewGuid().ToString("N"),
            [
                CSharpSyntaxTree.ParseText(source, parseOpts, path: "/workspace/Api/V1/MultiSpecResource.cs"),
                CSharpSyntaxTree.ParseText(content, parseOpts, path: files[0].FullOutputPath)
            ]);

        var alc = new AssemblyLoadContext("CollidingCollectionsAlc", isCollectible: true);
        try
        {
            var asm = alc.LoadFromStream(peStream);
            var resType = asm.GetType("CollidingCollections.Api.V1.MultiSpecResource", throwOnError: true)!;
            var specAType = asm.GetType("A.Spec", throwOnError: true)!;
            var specBType = asm.GetType("B.Spec", throwOnError: true)!;

            dynamic original = Activator.CreateInstance(resType)!;
            original.ApiVersion = "test.io/v1";
            original.Kind = "MultiSpecResource";
            original.Metadata.Name = "multi-1";

            dynamic a = Activator.CreateInstance(specAType)!;
            a.NameA = "alpha";
            dynamic b = Activator.CreateInstance(specBType)!;
            b.CodeB = 42;

            original.Spec.ListA.Add(a);
            original.Spec.ListB.Add(b);
            original.Spec.DictA["k1"] = a;
            original.Spec.DictB["k2"] = b;

            var json = KubeJsonSerializer.Serialize((object)original, resType);
            Assert.Contains("\"alpha\"", json);
            Assert.Contains("42", json);

            var roundTripped = KubeJsonSerializer.Deserialize(json, resType);
            Assert.NotNull(roundTripped);
            Assert.Equal("alpha", (string)((dynamic)roundTripped!).Spec.ListA[0].NameA);
            Assert.Equal(42, (int)((dynamic)roundTripped!).Spec.DictB["k2"].CodeB);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void Generate_AllocatesUniqueStjContextNamesAcrossCollidingNormalizedNamespacesWithoutCs8785()
    {
        const string source = """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace A.B
            {
                [KubebuilderObject(Root = true, GenerateDeepCopy = true)]
                public partial class FirstResource : CustomResource<FirstSpec> { }

                public partial class FirstSpec
                {
                    public string Name { get; set; } = string.Empty;
                }
            }

            namespace AB
            {
                [KubebuilderObject(Root = true, GenerateDeepCopy = true)]
                public partial class SecondResource : CustomResource<SecondSpec> { }

                public partial class SecondSpec
                {
                    public int Count { get; set; }
                }
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/CollidingNamespaces.cs"] = source
        });

        var files = new DeepCopyGenerator().Generate(loaded);
        Assert.Single(files);
        var content = files[0].Content;

        Assert.Contains("ABJsonSerializerContext", content);
        Assert.Contains("AB_2JsonSerializerContext", content);
        Assert.Contains("ABAotInitializer", content);
        Assert.Contains("AB_2AotInitializer", content);

        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        using var peStream = GeneratedCode.CompileWithStjGenerator(
            "CollidingNamespaceContextsTest_" + Guid.NewGuid().ToString("N"),
            [
                CSharpSyntaxTree.ParseText(source, parseOpts, path: "/workspace/Api/CollidingNamespaces.cs"),
                CSharpSyntaxTree.ParseText(content, parseOpts, path: files[0].FullOutputPath)
            ]);

        var alc = new AssemblyLoadContext("CollidingNsAlc", isCollectible: true);
        try
        {
            var asm = alc.LoadFromStream(peStream);
            var firstType = asm.GetType("A.B.FirstResource", throwOnError: true)!;
            var secondType = asm.GetType("AB.SecondResource", throwOnError: true)!;

            // Force module initializer by instantiating one type, then verify BOTH namespaces registered
            _ = Activator.CreateInstance(firstType);
            Assert.True(KubeJsonSerializer.TryGetTypeInfo(firstType, out _));
            Assert.True(KubeJsonSerializer.TryGetTypeInfo(secondType, out _));
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void Generate_RegistersJsonIgnoredFallbackTypesAndRejectsInaccessibleFallbackTypes()
    {
        const string validSource = """
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace Fallback.Api.V1;

            public class LocalOnly
            {
                public LocalOnly() => Scopes = [];
                public string Token { get; set; } = string.Empty;
                public List<string> Scopes { get; set; } = [];
            }

            [KubebuilderObject(Root = true, GenerateDeepCopy = true)]
            public partial class CachedResource : CustomResource<CachedSpec> { }

            public partial class CachedSpec
            {
                public string Name { get; set; } = string.Empty;

                [JsonIgnore]
                public LocalOnly Cache { get; set; } = new();

                [JsonIgnore]
                public List<LocalOnly> ExtraCaches { get; set; } = [];
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/CachedResource.cs"] = validSource
        });

        var files = new DeepCopyGenerator().Generate(loaded);
        Assert.Single(files);
        var content = files[0].Content;

        Assert.Contains("JsonSerializable(typeof(global::Fallback.Api.V1.LocalOnly))", content);

        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        using var peStream = GeneratedCode.CompileWithStjGenerator(
            "JsonIgnoreFallbackTest_" + Guid.NewGuid().ToString("N"),
            [
                CSharpSyntaxTree.ParseText(validSource, parseOpts, path: "/workspace/Api/V1/CachedResource.cs"),
                CSharpSyntaxTree.ParseText(content, parseOpts, path: files[0].FullOutputPath)
            ]);

        var alc = new AssemblyLoadContext("JsonIgnoreFallbackAlc", isCollectible: true);
        try
        {
            var asm = alc.LoadFromStream(peStream);
            var resType = asm.GetType("Fallback.Api.V1.CachedResource", throwOnError: true)!;
            var localOnlyType = asm.GetType("Fallback.Api.V1.LocalOnly", throwOnError: true)!;

            dynamic original = Activator.CreateInstance(resType)!;
            original.Spec.Name = "prod";
            original.Spec.Cache.Token = "secret-1";
            original.Spec.Cache.Scopes.Add("read");

            dynamic extra = Activator.CreateInstance(localOnlyType)!;
            extra.Token = "extra-1";
            original.Spec.ExtraCaches.Add(extra);

            dynamic copy = original.DeepCopy();
            Assert.False(ReferenceEquals(original.Spec.Cache, copy.Spec.Cache));
            Assert.Equal("secret-1", (string)copy.Spec.Cache.Token);

            copy.Spec.Cache.Token = "mutated";
            copy.Spec.Cache.Scopes[0] = "write";
            copy.Spec.ExtraCaches[0].Token = "mutated-extra";

            Assert.Equal("secret-1", (string)original.Spec.Cache.Token);
            Assert.Equal("read", (string)original.Spec.Cache.Scopes[0]);
            Assert.Equal("extra-1", (string)original.Spec.ExtraCaches[0].Token);
        }
        finally
        {
            alc.Unload();
        }

        // Inaccessible protected nested non-partial fallback type MUST fail loudly with a clear diagnostic exception
        const string inaccessibleSource = """
            using KubeMachinery.Annotations;

            namespace Fallback.Inaccessible.V1;

            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class InaccessibleHolder
            {
                protected class HiddenState
                {
                    public string Secret { get; set; } = string.Empty;
                }

                protected HiddenState? State { get; set; }
            }
            """;

        var inaccessibleLoaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/InaccessibleHolder.cs"] = inaccessibleSource
        });

        var ex = Assert.Throws<InvalidOperationException>(() => new DeepCopyGenerator().Generate(inaccessibleLoaded));
        Assert.Contains("HiddenState", ex.Message);
        Assert.Contains("not accessible", ex.Message);
    }

    [Fact]
    public void Generate_CompilesAndDeepCopiesNullableStructsJsonElementsAndNestedInterfaceCollections()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Text.Json;
            using KubeMachinery.Annotations;

            namespace NullableNested.Api.V1;

            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial struct Spec
            {
                public string Name { get; set; }
                public List<string> Tags { get; set; }
            }

            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class SetContainer
            {
                public List<Spec?> NullableSpecs { get; set; } = [];
                public Dictionary<string, Spec?> NullableSpecMap { get; set; } = new();
                public List<JsonElement?> NullableJsonElements { get; set; } = [];
                public List<IList<string>> ListOfIList { get; set; } = [];
                public IList<IList<string>> IListOfIList { get; set; } = [];
                public List<IList<string>?> ListOfNullableIList { get; set; } = [];
            }

            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class InitContainer
            {
                public List<Spec?> NullableSpecs { get; init; } = [];
                public Dictionary<string, Spec?> NullableSpecMap { get; init; } = new();
                public List<JsonElement?> NullableJsonElements { get; init; } = [];
                public List<IList<string>> ListOfIList { get; init; } = [];
                public IList<IList<string>> IListOfIList { get; init; } = [];
                public Dictionary<string, IList<Spec?>> DictOfIListNullableSpec { get; init; } = new();
                public Spec?[]? NullableSpecArray { get; init; }
            }

            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial record RecordContainer(
                List<Spec?> NullableSpecs,
                Dictionary<string, Spec?> NullableSpecMap,
                List<JsonElement?> NullableJsonElements,
                List<IList<string>> ListOfIList,
                IList<IList<string>> IListOfIList);
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/NullableNested.cs"] = source
        });

        var files = new DeepCopyGenerator().Generate(loaded);
        Assert.Single(files);
        var content = files[0].Content;

        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        using var peStream = GeneratedCode.CompileWithStjGenerator(
            "NullableNestedTest_" + Guid.NewGuid().ToString("N"),
            [
                CSharpSyntaxTree.ParseText(source, parseOpts, path: "/workspace/Api/V1/NullableNested.cs"),
                CSharpSyntaxTree.ParseText(content, parseOpts, path: files[0].FullOutputPath)
            ]);

        var alc = new AssemblyLoadContext("NullableNestedAlc", isCollectible: true);
        try
        {
            var asm = alc.LoadFromStream(peStream);
            var specType = asm.GetType("NullableNested.Api.V1.Spec", throwOnError: true)!;
            var initType = asm.GetType("NullableNested.Api.V1.InitContainer", throwOnError: true)!;

            var specVal = Activator.CreateInstance(specType)!;
            specType.GetProperty("Name")!.SetValue(specVal, "s1");
            specType.GetProperty("Tags")!.SetValue(specVal, new List<string> { "t1" });

            dynamic initOrig = Activator.CreateInstance(initType)!;
            var nullableSpecList = initType.GetProperty("NullableSpecs")!.GetValue(initOrig)!;
            nullableSpecList.GetType().GetMethod("Add")!.Invoke(nullableSpecList, new object?[] { specVal });
            nullableSpecList.GetType().GetMethod("Add")!.Invoke(nullableSpecList, new object?[] { null });

            var nullableSpecMap = initType.GetProperty("NullableSpecMap")!.GetValue(initOrig)!;
            nullableSpecMap.GetType().GetMethod("Add")!.Invoke(nullableSpecMap, new object?[] { "k1", specVal });
            nullableSpecMap.GetType().GetMethod("Add")!.Invoke(nullableSpecMap, new object?[] { "k2", null });

            using var doc = System.Text.Json.JsonDocument.Parse("{\"x\":1}");
            initOrig.NullableJsonElements.Add((System.Text.Json.JsonElement?)doc.RootElement.Clone());
            initOrig.NullableJsonElements.Add((System.Text.Json.JsonElement?)null);

            initOrig.ListOfIList.Add(new List<string> { "a" });
            initOrig.IListOfIList.Add(new List<string> { "b" });

            dynamic copy = initOrig.DeepCopy();
            copy.ListOfIList[0][0] = "mutated-a";
            copy.IListOfIList[0][0] = "mutated-b";

            var copiedSpecBoxed = copy.NullableSpecs[0];
            ((List<string>)specType.GetProperty("Tags")!.GetValue(copiedSpecBoxed)!)[0] = "mutated-tag";

            Assert.Equal("a", (string)initOrig.ListOfIList[0][0]);
            Assert.Equal("b", (string)initOrig.IListOfIList[0][0]);
            Assert.Null(copy.NullableSpecs[1]);
            Assert.Null(copy.NullableJsonElements[1]);
            var copiedJsonElem = (System.Text.Json.JsonElement)copy.NullableJsonElements[0];
            Assert.Equal(1, copiedJsonElem.GetProperty("x").GetInt32());
            var origSpecBoxed = initOrig.NullableSpecs[0];
            Assert.Equal("t1", ((List<string>)specType.GetProperty("Tags")!.GetValue(origSpecBoxed)!)[0]);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void Generate_GenericDeepCopyDeeplyIsolatesMutableTypeArgumentsWithoutAliasing()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace GenericCopy.Api.V1;

            [KubebuilderObject(Root = true, GenerateDeepCopy = true)]
            public partial class GenericCrd : CustomResource<GenericSpec>
            {
            }

            public partial class GenericSpec
            {
                public Box<List<int>> Data { get; set; } = new();
                public Box<List<int>?> NullableData { get; set; } = new();
                public Box<InnerModel> ModelBox { get; set; } = new();
                public Box<string> TextBox { get; set; } = new();
                public StructBox<MutablePoint> PointBox { get; set; } = new();
                public RecordBox<List<int>>? RecordListBox { get; set; }

                [JsonIgnore]
                public Box<Dictionary<string, int>> IgnoredMapBox { get; set; } = new();
            }

            public partial class Box<T>
            {
                public T Value { get; set; } = default!;
                public List<T> History { get; set; } = [];
            }

            public partial class StructBox<T> where T : struct
            {
                public T Value { get; set; }
            }

            public partial record RecordBox<T>(T Value);

            public struct MutablePoint
            {
                public List<int> Coords { get; set; }
            }

            // Ensure outer type parameter named TValue does not cause CS0693 with generated helper
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class NamedParamBox<TValue>
            {
                public TValue Value { get; set; } = default!;
            }

            public partial class InnerModel
            {
                public string Label { get; set; } = string.Empty;
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/GenericCrd.cs"] = source
        });

        var files = new DeepCopyGenerator().Generate(loaded);
        Assert.Single(files);
        var content = files[0].Content;

        Assert.Contains("__DeepCopyGeneric", content);
        Assert.Contains("JsonSerializable(typeof(global::System.Collections.Generic.List<int>))", content);
        Assert.Contains("JsonSerializable(typeof(global::System.Collections.Generic.Dictionary<string, int>))", content);

        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        using var peStream = GeneratedCode.CompileWithStjGenerator(
            "GenericDeepCopyTest_" + Guid.NewGuid().ToString("N"),
            [
                CSharpSyntaxTree.ParseText(source, parseOpts, path: "/workspace/Api/V1/GenericCrd.cs"),
                CSharpSyntaxTree.ParseText(content, parseOpts, path: files[0].FullOutputPath)
            ]);

        var alc = new AssemblyLoadContext("GenericDeepCopyAlc", isCollectible: true);
        try
        {
            var asm = alc.LoadFromStream(peStream);
            var crdType = asm.GetType("GenericCopy.Api.V1.GenericCrd", throwOnError: true)!;
            var innerType = asm.GetType("GenericCopy.Api.V1.InnerModel", throwOnError: true)!;

            dynamic original = Activator.CreateInstance(crdType)!;
            original.Spec.Data.Value = new List<int> { 1, 2, 3 };
            original.Spec.Data.History.Add(new List<int> { 10, 20 });
            original.Spec.NullableData.Value = null;

            dynamic inner = Activator.CreateInstance(innerType)!;
            inner.Label = "orig";
            original.Spec.ModelBox.Value = inner;
            original.Spec.TextBox.Value = "hello";
            original.Spec.IgnoredMapBox.Value = new Dictionary<string, int> { ["k"] = 7 };

            var pointType = asm.GetType("GenericCopy.Api.V1.MutablePoint", throwOnError: true)!;
            var pt = Activator.CreateInstance(pointType)!;
            pointType.GetProperty("Coords")!.SetValue(pt, new List<int> { 5, 6 });
            original.Spec.PointBox.GetType().GetProperty("Value")!.SetValue(original.Spec.PointBox, pt);

            var recBoxType = asm.GetType("GenericCopy.Api.V1.RecordBox`1", throwOnError: true)!.MakeGenericType(typeof(List<int>));
            dynamic recBox = Activator.CreateInstance(recBoxType, new List<int> { 100, 200 })!;
            original.Spec.RecordListBox = recBox;

            dynamic copy = original.DeepCopy();

            Assert.False(ReferenceEquals(original.Spec.Data.Value, copy.Spec.Data.Value));
            Assert.False(ReferenceEquals(original.Spec.Data.History[0], copy.Spec.Data.History[0]));
            Assert.False(ReferenceEquals(original.Spec.ModelBox.Value, copy.Spec.ModelBox.Value));
            Assert.False(ReferenceEquals(original.Spec.IgnoredMapBox.Value, copy.Spec.IgnoredMapBox.Value));
            Assert.False(ReferenceEquals(original.Spec.RecordListBox.Value, copy.Spec.RecordListBox.Value));
            Assert.Null(copy.Spec.NullableData.Value);
            Assert.Equal("hello", (string)copy.Spec.TextBox.Value);

            copy.Spec.Data.Value.Add(99);
            copy.Spec.Data.History[0].Add(99);
            copy.Spec.ModelBox.Value.Label = "mutated";
            copy.Spec.IgnoredMapBox.Value["k"] = 999;
            copy.Spec.RecordListBox.Value.Add(999);
            var copiedPt = copy.Spec.PointBox.GetType().GetProperty("Value")!.GetValue(copy.Spec.PointBox)!;
            ((List<int>)pointType.GetProperty("Coords")!.GetValue(copiedPt)!).Add(999);

            Assert.Equal(new[] { 1, 2, 3 }, (IEnumerable<int>)original.Spec.Data.Value);
            Assert.Equal(new[] { 10, 20 }, (IEnumerable<int>)original.Spec.Data.History[0]);
            Assert.Equal("orig", (string)original.Spec.ModelBox.Value.Label);
            Assert.Equal(7, (int)original.Spec.IgnoredMapBox.Value["k"]);
            Assert.Equal(new[] { 100, 200 }, (IEnumerable<int>)original.Spec.RecordListBox.Value);
            var origPt = original.Spec.PointBox.GetType().GetProperty("Value")!.GetValue(original.Spec.PointBox)!;
            Assert.Equal(new[] { 5, 6 }, (List<int>)pointType.GetProperty("Coords")!.GetValue(origPt)!);
        }
        finally
        {
            alc.Unload();
        }
    }
}
