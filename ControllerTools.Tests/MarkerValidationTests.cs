using ControllerTools.Crd;
using ControllerTools.DeepCopy;
using ControllerTools.Loader;
using ControllerTools.Markers;
using ControllerTools.Rbac;
using ControllerTools.Webhook;
using KubeMachinery.Serialization;
using Microsoft.CodeAnalysis.CSharp;
using System.Text.Json.Nodes;
using Xunit;

namespace ControllerTools.Tests;

public sealed class MarkerValidationTests
{
    private const string Webhook =
        "+kubebuilder:webhook:path=/validate,mutating=false,failurePolicy=fail,sideEffects=None,groups=apps,resources=deployments,verbs=create,versions=v1,name=v.kb.io,admissionReviewVersions=v1";

    private static LoadedCompilation Load(string markers) =>
        GeneratedCode.Load("\n" + string.Join('\n', markers.Split('\n').Select(m => "// " + m)) + "\npublic class Host { }");

    private static ParsedMarker Parse(string comment) =>
        Assert.Single(MarkerCommentParser.ParseSyntaxTreeComments(CSharpSyntaxTree.ParseText(comment + "\nclass Host { }")));

    private static JsonObject Rule(string markers, int index = 0) =>
        KubeYamlSerializer.Deserialize<JsonObject>(new RbacGenerator().Generate(Load(markers))!.YamlContent)!["rules"]![index]!.AsObject();

    private static string RejectsWebhook(string marker) =>
        Assert.Throws<InvalidOperationException>(() => new WebhookGenerator().Generate(Load(marker))).Message;

    [Theory]
    [InlineData("validation:UniqueItems")]
    [InlineData("validation:items:ExclusiveMaximum")]
    [InlineData("validation:ExclusiveMinimum")]
    [InlineData("object:root")]
    [InlineData("object:generate")]
    public void BooleanCommentsRequireExplicitValues(string name)
    {
        var marker = Parse("// +kubebuilder:" + name);
        var target = name.StartsWith("object", StringComparison.Ordinal) ? MarkerTarget.Type : MarkerTarget.Field;
        Assert.Contains("value is required", Assert.Throws<InvalidOperationException>(() => MarkerRegistry.Validate(marker, target)).Message);
        foreach (var value in new[] { "true", "false" })
            MarkerRegistry.Validate(Parse("// " + marker.RawText + "=" + value), target);
    }

    [Theory]
    [InlineData("nullable")]
    [InlineData("kubebuilder:validation:Optional")]
    [InlineData("kubebuilder:validation:items:XEmbeddedResource")]
    [InlineData("kubebuilder:pruning:PreserveUnknownFields")]
    public void EmptyMarkersAcceptOnlyEmptyAssignments(string name)
    {
        MarkerRegistry.Validate(Parse("// +" + name), MarkerTarget.Field);
        MarkerRegistry.Validate(Parse("// +" + name + "="), MarkerTarget.Field);
        Assert.Throws<InvalidOperationException>(() => MarkerRegistry.Validate(Parse("// +" + name + "=true"), MarkerTarget.Field));
    }

    [Theory]
    [InlineData("optionalOldSelf")]
    [InlineData("optionalOldSelf=\"true\"")]
    [InlineData("message=\"bad\\q\"")]
    public void NamedArgumentsPreserveGoTokenTypes(string argument)
    {
        Assert.Throws<InvalidOperationException>(() =>
        {
            var marker = Parse("// +kubebuilder:validation:items:XValidation:rule=true," + argument);
            MarkerRegistry.Validate(marker, MarkerTarget.Field);
        });
    }

    // --- M2 ---

    [Theory]
    [InlineData("+kubebuilder:webhook:mutating=ture,name=a", "ture")]
    [InlineData("+kubebuilder:webhook:mutating=true", "name")]
    [InlineData("+kubebuilder:webhook:name=a,timeoutSeconds=ten", "ten")]
    [InlineData("+kubebuilder:validation:MaxItems=ten", "ten")]
    [InlineData("+kubebuilder:validation:Minimum=low", "low")]
    [InlineData("+kubebuilder:validation:UniqueItems=ture", "ture")]
    [InlineData("+kubebuilder:validation:MaxItems", "value is required")]
    [InlineData("+kubebuilder:validation:Type=float", "integer")]
    [InlineData("+kubebuilder:printcolumn:name=Age,type=date", "JSONPath")]
    [InlineData("+kubebuilder:printcolumn:name=Age,type=date,JSONPath=.a,widht=1", "widht")]
    [InlineData("+kubebuilder:storageversion=true", "does not take a value")]
    [InlineData("+kubebuilder:subresource:scale:specpath=.spec.replicas", "statuspath")]
    [InlineData("+kubebuilder:validaton:Optional", "unknown marker")]
    [InlineData("+kubebuilder:validation:Maxitems2=1", "unknown marker")]
    [InlineData("+kubebuilder:rbac:groups=apps,resources=pods", "verbs")]
    [InlineData("+listType=bag", "atomic")]
    public void InvalidMarkerIsRejectedByEveryGenerator(string marker, string expected)
    {
        foreach (var generate in (Action<LoadedCompilation>[])
                 [
                     l => new CrdGenerator().Generate(l),
                     l => new RbacGenerator().Generate(l),
                     l => new WebhookGenerator().Generate(l),
                     l => new DeepCopyGenerator().Generate(l)
                 ])
        {
            var message = Assert.Throws<InvalidOperationException>(() => generate(Load(marker))).Message;
            Assert.Contains(expected, message);
            Assert.Contains("/workspace/Api/V1/Types.cs:2", message);
        }
    }

    [Theory]
    [InlineData("+kubebuilder:scaffold:imports")]
    [InlineData("+kubebuilder:scaffold:cmd-webhook-certificates-flags")]
    [InlineData("+kubebuilder:docs-gen:collapse=Imports")]
    [InlineData("+othertool:anything=1")]
    [InlineData("+ 1 is not a marker")]
    public void ForeignMarkersAreIgnored(string marker) => Assert.Null(new RbacGenerator().Generate(Load(marker)));

    [Fact]
    public void InvalidScopeIsRejected()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new CrdGenerator().Generate(GeneratedCode.Load("""
            using KubeMachinery.Schema;
            // +kubebuilder:resource:group=example.io,version=v1,scope=Clustered
            public class Widget : CustomResource { }
            """)));
        Assert.Contains("Clustered", error.Message);
        Assert.Contains("Types.cs:2", error.Message);
    }

    // --- M8 ---

    [Fact]
    public void AssignmentInsideAValueIsNotADelimiter()
    {
        Assert.Equal("^a:=b$", Parse("// +kubebuilder:validation:Pattern=^a:=b$").GetPositionalString());
        Assert.Equal("5", Parse("// +kubebuilder:default:=5").PositionalValue);
        Assert.Equal("a=b", Parse("// +kubebuilder:validation:Pattern=a=b").GetPositionalString());
    }

    [Fact]
    public void ApostropheInUnquotedTextDoesNotSwallowSeparators()
    {
        var marker = Parse("// +kubebuilder:validation:XValidation:rule=self.a > 0,message=don't do this,reason=FieldValueInvalid");
        Assert.Equal("don't do this", marker.GetString("message"));
        Assert.Equal("FieldValueInvalid", marker.GetString("reason"));
        Assert.Equal(["don't", "stop"], Parse("// +kubebuilder:validation:Enum=don't;stop").GetPositionalList()!);
        Assert.Equal("'x'", Parse("// +kubebuilder:validation:XValidation:rule='x',message=x").GetString("rule"));
        Assert.Throws<InvalidOperationException>(() => Parse("// +kubebuilder:validation:XValidation:rule='a,b;c',message=x"));
    }

    [Fact]
    public void XmlEntitiesAreDecodedOnlyInDocumentationComments()
    {
        Assert.Equal("a < b && c > \"d\" + 'e'", Parse(
            "/// +kubebuilder:validation:XValidation:rule=`a &lt; b &amp;&amp; c &gt; &quot;d&quot; + &apos;e&apos;`").GetString("rule"));
        Assert.Equal("a &lt; b", Parse("// +kubebuilder:validation:Pattern=a &lt; b").GetPositionalString());
    }

    [Theory]
    [InlineData("/** +kubebuilder:validation:MinLength=3 */")]
    [InlineData("/**\n * Some text.\n * +kubebuilder:validation:MinLength=3\n */")]
    [InlineData("/* +kubebuilder:validation:MinLength=3 */")]
    public void BlockCommentsAreParsed(string comment)
    {
        var marker = Parse(comment);
        Assert.Equal("kubebuilder:validation:MinLength", marker.Name);
        Assert.Equal(3, marker.GetPositionalInt());
    }

    // --- RBAC ---

    [Fact]
    public void WildcardVerbAbsorbsTheOthers()
    {
        Assert.Equal(["*"], Rule("+kubebuilder:rbac:groups=apps,resources=pods,verbs=get;*;list")["verbs"]!.AsArray().Select(v => (string)v!));
        Assert.Equal(["*"], Rule(
            "+kubebuilder:rbac:groups=apps,resources=pods,verbs=get\n+kubebuilder:rbac:groups=apps,resources=pods,verbs=*")["verbs"]!
            .AsArray().Select(v => (string)v!));
    }

    [Theory]
    [InlineData("+kubebuilder:rbac:groups=apps,verbs=get")]
    [InlineData("+kubebuilder:rbac:verbs=get")]
    [InlineData("+kubebuilder:rbac:groups=apps,urls=/metrics,verbs=get")]
    [InlineData("+kubebuilder:rbac:urls=/metrics,verbs=get,namespace=ns")]
    public void IncompleteRbacRuleIsRejected(string marker) =>
        Assert.Contains("Types.cs:2", Assert.Throws<InvalidOperationException>(() => new RbacGenerator().Generate(Load(marker))).Message);

    [Fact]
    public void ResourcesAndUrlsBecomeSeparateRules()
    {
        const string marker = "+kubebuilder:rbac:groups=apps,resources=pods,urls=/metrics,verbs=get";
        Assert.Null(Rule(marker, 0)["resources"]);
        Assert.Null(Rule(marker, 1)["nonResourceURLs"]);
        Assert.Null(Rule("+kubebuilder:rbac:urls=/metrics,verbs=get")["apiGroups"]);
    }

    // --- Webhooks ---

    [Theory]
    [InlineData("failurePolicy=fail", "failurePolicy=Maybe", "failurePolicy")]
    [InlineData("sideEffects=None", "sideEffects=Some", "sideEffects")]
    [InlineData("verbs=create", "verbs=UPADTE", "UPADTE")]
    [InlineData("name=v.kb.io", "name=v.kb.io,matchPolicy=Fuzzy", "matchPolicy")]
    [InlineData("mutating=false", "mutating=true,reinvocationPolicy=Always", "reinvocationPolicy")]
    [InlineData("name=v.kb.io", "name=v.kb.io,reinvocationPolicy=Never", "mutating")]
    [InlineData("path=/validate", "path=validate", "path")]
    [InlineData("path=/validate", "path=/a?b", "path")]
    [InlineData("name=v.kb.io", "name=v.kb.io,servicePort=70000", "servicePort")]
    [InlineData("name=v.kb.io", "name=v.kb.io,timeoutSeconds=31", "timeoutSeconds")]
    [InlineData("name=v.kb.io", "name=v.kb.io,webhookVersions=v1beta1", "v1beta1")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`[]`", "JSON object")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{`", "valid JSON")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"namespaceSelecter\":{}}`", "namespaceSelecter")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"namespaceSelector\":{\"matchLabel\":{}}}`", "matchLabel")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"timeoutSeconds\":\"5\"}`", "timeoutSeconds")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"timeoutSeconds\":99}`", "timeoutSeconds")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"timeoutSeconds\":10.5}`", "timeoutSeconds")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"clientConfig\":{\"url\":\"https://example.com/hook\"}}`", "clientConfig")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"clientConfig\":{\"service\":null}}`", "clientConfig")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"clientConfig\":{\"service\":{\"port\":443.5}}}`", "servicePort")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"rules\":[{\"apiGroups\":[\"\"],\"apiVersions\":[\"v1\"],\"operations\":[\"BOGUS\"],\"resources\":[\"pods\"]}]}`", "BOGUS")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"rules\":[{\"apiGroups\":[\"\"],\"apiVersions\":[\"v1\"],\"operations\":[\"CREATE\"],\"resources\":[\"pods\"],\"scope\":\"BadScope\"}]}`", "scope")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"failurePolicy\":\"Fail\",\"failurePolicy\":\"Ignore\"}`", "duplicate JSON key")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"namespaceSelector\":{\"matchLabels\":{\"env\":123}}}`", "String")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"matchConditions\":[{\"name\":\"x\",\"$patc\":\"delete\"}]}`", "$patc")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"$setElementOrder/notAField\":[]}`", "notAField")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"$retainKeys\":[\"name\"],\"failurePolicy\":\"Ignore\"}`", "$retainKeys")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"rules\":[{\"$patch\":\"delete\"}]}`", "$patch")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"failurePolicy\":\"Maybe\"}`", "failurePolicy")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"reinvocationPolicy\":\"Never\"}`", "reinvocationPolicy")]
    [InlineData("name=v.kb.io", "name=v.kb.io,patch=`{\"sideEffects\":null}`", "sideEffects")]
    public void InvalidWebhookIsRejected(string original, string replacement, string expected)
    {
        var message = RejectsWebhook(Webhook.Replace(original, replacement));
        Assert.Contains(expected, message);
        Assert.Contains("Types.cs:2", message);
    }

    [Fact]
    public void ValidWebhookPatchIsMerged()
    {
        var yaml = new WebhookGenerator().Generate(Load(Webhook.Replace(
            "name=v.kb.io",
            "name=v.kb.io,patch=`{\"namespaceSelector\":{\"matchLabels\":{\"a\":\"b\"}},\"matchConditions\":[{\"name\":\"n\",\"expression\":\"true\"}],\"failurePolicy\":\"Ignore\"}`")))!.YamlContent;
        Assert.Contains("matchLabels:", yaml);
        Assert.Contains("expression:", yaml);
        Assert.Contains("failurePolicy: Ignore", yaml);
    }

    [Fact]
    public void WebhookPatchIntroducingDuplicateNameIsRejected()
    {
        var second = Webhook.Replace("name=v.kb.io", "name=v2.kb.io,patch=`{\"name\":\"v.kb.io\"}`");
        var message = RejectsWebhook(Webhook + "\n" + second);
        Assert.Contains("Duplicate webhook name 'v.kb.io'", message);
    }

    [Fact]
    public void StrategicMergeDirectivesWorkInWebhookPatches()
    {
        var marker = Webhook
            .Replace("admissionReviewVersions=v1", "admissionReviewVersions=v1;v1beta1")
            .Replace(
                "name=v.kb.io",
                "name=v.kb.io,patch=`{\"$deleteFromPrimitiveList/admissionReviewVersions\":[\"v1beta1\"],\"matchConditions\":[{\"name\":\"c1\",\"expression\":\"true\"},{\"name\":\"c2\",\"expression\":\"false\"}],\"$setElementOrder/matchConditions\":[{\"name\":\"c2\"},{\"name\":\"c1\"}]}`");
        var doc = KubeYamlSerializer.Deserialize<JsonObject>(new WebhookGenerator().Generate(Load(marker))!.YamlContent)!;
        var wh = doc["webhooks"]![0]!.AsObject();
        Assert.Equal(["v1"], wh["admissionReviewVersions"]!.AsArray().Select(x => (string)x!));
        Assert.Equal(["c2", "c1"], wh["matchConditions"]!.AsArray().Select(x => (string)x!["name"]!));

        // Directives inside replacement arrays such as rules are executed and stripped rather than emitted verbatim
        var rulesPatch = Webhook.Replace(
            "name=v.kb.io",
            "name=v.kb.io,patch=`{\"rules\":[{\"$retainKeys\":[\"apiGroups\",\"apiVersions\",\"operations\",\"resources\"],\"apiGroups\":[\"\"],\"apiVersions\":[\"v1\"],\"operations\":[\"CREATE\"],\"resources\":[\"pods\"]}]}`");
        var rulesYaml = new WebhookGenerator().Generate(Load(rulesPatch))!.YamlContent;
        Assert.DoesNotContain("$retainKeys", rulesYaml);
    }

    // --- Wave 2 Parity: Marker Target Validation, Detached File Comments & Required Webhook Args ---

    [Theory]
    [InlineData("public class Host {\n    // +kubebuilder:subresource:status\n    public int P { get; set; }\n}", "cannot be applied to a field/property")]
    [InlineData("public class Host {\n    // +kubebuilder:printcolumn:name=A,type=string,JSONPath=.spec.a\n    public int P { get; set; }\n}", "cannot be applied to a field/property")]
    [InlineData("// +k8s:immutable\npublic class Host { public int P { get; set; } }", "cannot be applied to a type")]
    [InlineData("public class Host {\n    // +groupName=example.io\n    public int P { get; set; }\n}", "cannot be applied to a field/property")]
    public void MisplacedMarkerTargetIsRejected(string source, string expected)
    {
        var loaded = GeneratedCode.Load("using KubeMachinery.Schema;\n" + source);
        var msg = Assert.Throws<InvalidOperationException>(() => new CrdGenerator().Generate(loaded)).Message;
        Assert.Contains(expected, msg);
    }

    [Fact]
    public void DetachedFileMarkersAboveBlankLineDoNotLeakOntoFirstType()
    {
        const string source = """
            // +groupName=example.io
            // +versionName=v1
            // +kubebuilder:object:generate=false

            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace T;

            // Explicit opt-in on FirstType must NOT be overridden by a leaked file-level comment if detached above blank line
            public partial class FirstType
            {
                public string Name { get; set; } = "";
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/First.cs"] = source
        });

        var typeSymbol = Assert.Single(loaded.DeclaredTypes, t => t.Name == "FirstType");
        var typeMeta = MarkerExtractor.ExtractTypeMetadata(typeSymbol);
        // File-level markers were detached above a blank line before `using`, so FirstType itself has NO type-level Object marker!
        Assert.Null(typeMeta.Object);
        Assert.Equal(false, loaded.DirectoryMarkers["/workspace/Api/V1"].GenerateDeepCopy);

        // Also test when there are NO usings/namespaces between the detached file-level comment and the first type:
        const string noUsingsSource = """
            // +kubebuilder:validation:Optional

            public class PlainDto
            {
                public string Name { get; set; } = "";
            }
            """;
        var loadedNoUsings = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/Plain.cs"] = noUsingsSource
        });
        // If +kubebuilder:validation:Optional had leaked onto PlainDto (Target.Type), CrdGenerator.Generate() would throw because
        // +kubebuilder:validation:Optional is only valid on Package and Field, NOT Type!
        Assert.Empty(new CrdGenerator().Generate(loadedNoUsings));
        Assert.True(loadedNoUsings.DirectoryMarkers["/workspace/Api/V1"].FieldsOptional);
    }

    [Theory]
    [InlineData("+kubebuilder:webhook:path=/v,failurePolicy=fail,sideEffects=None,groups=apps,resources=pods,verbs=create,versions=v1,name=v.kb.io,admissionReviewVersions=v1", "mutating")]
    [InlineData("+kubebuilder:webhook:path=/v,mutating=false,sideEffects=None,groups=apps,resources=pods,verbs=create,versions=v1,name=v.kb.io,admissionReviewVersions=v1", "failurePolicy")]
    [InlineData("+kubebuilder:webhook:path=/v,mutating=false,failurePolicy=fail,sideEffects=None,resources=pods,verbs=create,versions=v1,name=v.kb.io,admissionReviewVersions=v1", "groups")]
    [InlineData("+kubebuilder:webhook:path=/v,mutating=false,failurePolicy=fail,sideEffects=None,groups=apps,verbs=create,versions=v1,name=v.kb.io,admissionReviewVersions=v1", "resources")]
    [InlineData("+kubebuilder:webhook:path=/v,mutating=false,failurePolicy=fail,sideEffects=None,groups=apps,resources=pods,versions=v1,name=v.kb.io,admissionReviewVersions=v1", "verbs")]
    [InlineData("+kubebuilder:webhook:path=/v,mutating=false,failurePolicy=fail,sideEffects=None,groups=apps,resources=pods,verbs=create,name=v.kb.io,admissionReviewVersions=v1", "versions")]
    [InlineData("+kubebuilder:webhook:path=/v,mutating=false,failurePolicy=fail,sideEffects=None,groups=apps,resources=pods,verbs=create,versions=v1,admissionReviewVersions=v1", "name")]
    [InlineData("+kubebuilder:webhook:path=/v,mutating=false,failurePolicy=fail,sideEffects=None,groups=apps,resources=pods,verbs=create,versions=v1,name=v.kb.io", "admissionReviewVersions")]
    public void WebhookCommentMarkerRequiresUpstreamMandatoryArgumentsAtParseTime(string marker, string missingArg)
    {
        foreach (var generate in (Action<LoadedCompilation>[])
                 [
                     l => new CrdGenerator().Generate(l),
                     l => new RbacGenerator().Generate(l),
                     l => new WebhookGenerator().Generate(l),
                     l => new DeepCopyGenerator().Generate(l)
                 ])
        {
            var msg = Assert.Throws<InvalidOperationException>(() => generate(Load(marker))).Message;
            Assert.Contains(missingArg, msg);
        }
    }

    [Fact]
    public void WebhookSideEffectsIsOptionalAtMarkerParseTimeButRequiredForV1WebhookConfiguration()
    {
        const string withoutSideEffects =
            "+kubebuilder:webhook:path=/v,mutating=false,failurePolicy=fail,groups=apps,resources=pods,verbs=create,versions=v1,name=v.kb.io,admissionReviewVersions=v1";

        // Upstream pkg/webhook/parser.go marks SideEffects `marker:",optional"` at marker parse time,
        // so non-webhook generators do not fail marker parsing when sideEffects is omitted.
        Assert.Empty(new CrdGenerator().Generate(Load(withoutSideEffects)));
        Assert.Null(new RbacGenerator().Generate(Load(withoutSideEffects)));

        // WebhookGenerator requires sideEffects on v1 WebhookConfiguration unless supplied (e.g. via patch)
        Assert.Contains("sideEffects", RejectsWebhook(withoutSideEffects));

        var patched = withoutSideEffects + ",patch=`{\"sideEffects\":\"None\"}`";
        var generated = new WebhookGenerator().Generate(Load(patched));
        Assert.NotNull(generated);
        Assert.Contains("sideEffects: None", generated.YamlContent);
    }

    [Theory]
    [InlineData(
        """
        public class Reconciler
        {
            public void Reconcile()
            {
                // +kubebuilder:rbac:groups=apps,resources=pods,verbs=get
                var x = 1;
                _ = x;
            }
        }
        """,
        "unmatched location")]
    [InlineData(
        """
        // +optional

        namespace T;
        public class Plain { public string? Name { get; set; } }
        """,
        "cannot be applied to package/file scope")]
    [InlineData(
        """
        // +required

        namespace T;
        public class Plain { public string? Name { get; set; } }
        """,
        "cannot be applied to package/file scope")]
    [InlineData(
        """
        // +k8s:optional

        namespace T;
        public class Plain { public string? Name { get; set; } }
        """,
        "cannot be applied to package/file scope")]
    public void UnmatchedMethodBodyMarkersAndDirectoryLevelFieldOnlyAliasesAreRejected(string source, string expected)
    {
        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/InvalidTargets.cs"] = source
        });

        foreach (var generate in (Action<LoadedCompilation>[])
                 [
                     l => new CrdGenerator().Generate(l),
                     l => new RbacGenerator().Generate(l),
                     l => new WebhookGenerator().Generate(l),
                     l => new DeepCopyGenerator().Generate(l)
                 ])
        {
            var msg = Assert.Throws<InvalidOperationException>(() => generate(loaded)).Message;
            Assert.Contains(expected, msg);
        }
    }

    [Theory]
    [InlineData("// +groupName=foo\"bad\\q\"\npublic class A { }")]
    [InlineData("// +groupName=foo\"bar\npublic class A { }")]
    [InlineData("// +kubebuilder:deprecatedversion:warning=\"foo\"bar\npublic class A { }")]
    [InlineData("public class A {\n    // +kubebuilder:validation:XValidation:rule=self.a == \"bad\\q\"\n    public string? Name { get; set; }\n}")]
    [InlineData("public class A {\n    // +kubebuilder:validation:XValidation:rule=self.a == \"unterminated\n    public string? Name { get; set; }\n}")]
    public void MalformedEmbeddedQuotesInMarkersAreRejected(string source)
    {
        Assert.ThrowsAny<Exception>(() =>
        {
            var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
            {
                ["/workspace/Api/V1/BadQuotes.cs"] = source
            });
            new CrdGenerator().Generate(loaded);
        });
    }

    [Fact]
    public void LegacyK8sDeepCopyGenMarkersControlPackageTypeAndObjectInterfaceGeneration()
    {
        const string pkgSource = """
            // +k8s:deepcopy-gen=package,register

            namespace LegacyPkg;

            public partial class IncludedByPackage
            {
                public List<string> Tags { get; set; } = [];
            }

            // +k8s:deepcopy-gen=false
            public partial class OptedOutByLegacy
            {
                public List<string> Tags { get; set; } = [];
            }
            """;

        var pkgFiles = new DeepCopyGenerator().Generate(CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/LegacyPkg/Types.cs"] = pkgSource
        }));
        var pkgFile = Assert.Single(pkgFiles);
        Assert.Contains("LegacyPkg.IncludedByPackage", pkgFile.GeneratedTypeNames);
        Assert.DoesNotContain("LegacyPkg.OptedOutByLegacy", pkgFile.GeneratedTypeNames);

        const string typeSource = """
            namespace LegacyTypes;

            // +k8s:deepcopy-gen=true
            public partial class ExplicitTrue
            {
                public List<string> Tags { get; set; } = [];
            }

            // +k8s:deepcopy-gen:interfaces=k8s.io/apimachinery/pkg/runtime.Object
            public partial class LegacyRuntimeObject
            {
                public string Name { get; set; } = "";
            }

            // +k8s:deepcopy-gen:interfaces=example.com/OtherInterface
            public partial class OtherInterfaceOnly
            {
                public string Name { get; set; } = "";
            }

            // +kubebuilder:object:generate=false
            // +k8s:deepcopy-gen=true
            public partial class KubebuilderPrecedenceWins
            {
                public string Name { get; set; } = "";
            }
            """;

        var typeFiles = new DeepCopyGenerator().Generate(CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/LegacyTypes/Types.cs"] = typeSource
        }));
        var typeFile = Assert.Single(typeFiles);
        Assert.Contains("LegacyTypes.ExplicitTrue", typeFile.GeneratedTypeNames);
        Assert.Contains("LegacyTypes.LegacyRuntimeObject", typeFile.GeneratedTypeNames);
        Assert.DoesNotContain("LegacyTypes.OtherInterfaceOnly", typeFile.GeneratedTypeNames);
        Assert.DoesNotContain("LegacyTypes.KubebuilderPrecedenceWins", typeFile.GeneratedTypeNames);
        Assert.Contains("typeof(global::LegacyTypes.LegacyRuntimeObject)", typeFile.Content);
    }

    [Theory]
    [InlineData("+groupName={a,b}")]
    [InlineData("+kubebuilder:resource:path=foo[2026,invalid=oops]")]
    [InlineData("+kubebuilder:resource:path={a,b}")]
    public void ScalarDelimitersCannotBeHiddenByBrackets(string text)
    {
        Assert.Throws<InvalidOperationException>(() => MarkerRegistry.Validate(Parse("// " + text), MarkerTarget.Type));
    }

    [Fact]
    public void ListArgumentsAllowBracesAndQuotedCommas()
    {
        var marker = Parse("// +kubebuilder:rbac:verbs={get,list},groups=apps,resources={pods,\"a,b\"}");
        MarkerRegistry.Validate(marker, MarkerTarget.Package);
        Assert.Equal(["get", "list"], marker.GetStringList("verbs"));
        Assert.Equal(["pods", "a,b"], marker.GetStringList("resources"));
    }
}
