using System.Collections;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using k8s.Autorest;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace KubeMachinery.Tests;

public partial class KubeMachineryTests
{
    [Fact]
    public void SelectorsIntersectRequirementsAndRecognizeFirstOperator()
    {
        var labels = new Dictionary<string, string> { ["env"] = "", ["app"] = "bar" };
        Assert.True(LabelSelectorMatcher.Matches("env\tin\t(,prod),app notin(foo)", labels));
        Assert.False(LabelSelectorMatcher.Matches("env notin (,prod)", labels));
        Assert.False(LabelSelectorMatcher.Matches("app=foo,app==bar", labels));
        Assert.True(LabelSelectorMatcher.Matches("app=bar,app==bar", labels));
        Assert.False(FieldSelectorMatcher.Matches(FieldSelectorMatcher.Parse("app=foo,app=bar"), _ => ["bar"]));
        var fields = FieldSelectorMatcher.Parse("k=a!=b,k==a=b,k!=a==b");
        Assert.Equal(new("k", "a!=b", true), fields[0]);
        Assert.Equal(new("k", "a=b", true), fields[1]);
        Assert.Equal(new("k", "a==b", false), fields[2]);
    }

    [Theory]
    [InlineData("env in ()")]
    [InlineData("env notin ( )")]
    [InlineData("env in (x")]
    [InlineData("env in (x))")]
    [InlineData("env in ((x))")]
    [InlineData("=foo")]
    [InlineData("!")]
    [InlineData("env=dev,")]
    [InlineData(",app")]
    [InlineData("bad/key/name=ok")]
    [InlineData("env=-bad")]
    [InlineData("env in (ok,a b)")]
    [InlineData("env in x")]
    public void InvalidSelectorsThrow(string selector) =>
        Assert.Throws<FormatException>(() => LabelSelectorMatcher.Parse(selector));

    [Fact]
    public void ReferenceSettersEnforceIdentityAndScope()
    {
        var scheme = Scheme.CreateDefault();
        var owner = new V1Pod();
        var child = new V1Service { Metadata = new() { NamespaceProperty = "ns" } };
        Assert.Throws<ArgumentException>(() => OwnerReferenceHelper.SetControllerReference(owner, child, scheme));
        owner.Metadata = new() { Uid = "uid" };
        Assert.Throws<ArgumentException>(() => OwnerReferenceHelper.SetOwnerReference(owner, child, scheme));
        owner.Metadata = new() { Name = "pod" };
        Assert.Throws<ArgumentException>(() => OwnerReferenceHelper.SetOwnerReference(owner, child, scheme));
        owner.Metadata.Uid = "uid";
        Assert.Throws<InvalidOperationException>(() => OwnerReferenceHelper.SetOwnerReference(owner, new V1Node(), scheme));
        Assert.Throws<InvalidOperationException>(() => OwnerReferenceHelper.SetControllerReference(owner, child, scheme));
        owner.Metadata.NamespaceProperty = "ns";
        Assert.Throws<InvalidOperationException>(() => OwnerReferenceHelper.SetOwnerReference(owner,
            new V1Node { Metadata = new() { NamespaceProperty = "ns" } }, scheme));
        OwnerReferenceHelper.SetControllerReference(owner, child, scheme);
        OwnerReferenceHelper.SetOwnerReference(owner, child, scheme);
        Assert.True(Assert.Single(child.Metadata.OwnerReferences).BlockOwnerDeletion);
        OwnerReferenceHelper.SetOwnerReference(owner, child, scheme, false);
        Assert.False(Assert.Single(child.Metadata.OwnerReferences).BlockOwnerDeletion);
        owner.Metadata.Name = "other";
        Assert.Throws<InvalidOperationException>(() => OwnerReferenceHelper.SetControllerReference(owner, child, scheme));
        owner.Metadata.Name = "pod";
        owner.Metadata.Uid = "other-uid";
        Assert.Throws<InvalidOperationException>(() => OwnerReferenceHelper.SetControllerReference(owner, child, scheme));
        OwnerReferenceHelper.SetOwnerReference(new V1Node { Metadata = new() { Name = "node", Uid = "cluster" } }, child, scheme);
        Assert.Equal(2, child.Metadata.OwnerReferences.Count);
    }

    [Fact]
    public void StatusConditionsAreStoredByValue()
    {
        var source = new V1Condition { Type = "Ready", Status = "True" };
        var conditions = new List<V1Condition>();
        Assert.True(StatusConditions.SetStatusCondition(conditions, source));
        Assert.Equal(default, source.LastTransitionTime);
        Assert.NotEqual(default, conditions[0].LastTransitionTime);
        source.Status = "False";
        Assert.True(StatusConditions.IsStatusConditionTrue(conditions, "Ready"));
    }

    [Fact]
    public void ErrorHelpersReadStatusWireFieldsAndFallbackToHttpCode()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.BadRequest);
        var error = new HttpOperationException
        {
            Response = new HttpResponseMessageWrapper(response, """{"REASON":"AlreadyExists","CODE":409}""")
        };
        Assert.True(KubeErrorHelper.IsAlreadyExists(error));
        Assert.Equal(HttpStatusCode.Conflict, KubeErrorHelper.GetStatusCode(error));
        error.Response = new HttpResponseMessageWrapper(response, "<bad request>");
        Assert.Equal(HttpStatusCode.BadRequest, KubeErrorHelper.GetStatusCode(error));
        Assert.Null(KubeErrorHelper.GetReason(error));
    }

    [Fact]
    public void DeepCopyPreservesManagedFieldValuesAndLimitsNesting()
    {
        var map = new Hashtable
        {
            [1] = DateTime.UnixEpoch, [2] = DateTimeOffset.UnixEpoch, [3] = TimeSpan.FromDays(1), [4] = Guid.NewGuid()
        };
        var source = new V1ManagedFieldsEntry { FieldsV1 = map };
        var fields = Assert.IsType<Dictionary<string, object?>>(KubeDeepCopyHelper.DeepCopy(source).FieldsV1);
        for (var i = 1; i <= 4; i++) Assert.Equal(map[i], fields[i.ToString()]);
        map[5] = map;
        Assert.Throws<JsonException>(() => KubeDeepCopyHelper.DeepCopy(source));
        object nested = "leaf";
        for (var i = 0; i < 64; i++) nested = new object[] { nested };
        source.FieldsV1 = nested;
        Assert.NotNull(KubeDeepCopyHelper.DeepCopy(source));
        source.FieldsV1 = new object[] { nested };
        Assert.Throws<JsonException>(() => KubeDeepCopyHelper.DeepCopy(source));
    }

    [Fact]
    public void DefaultClientScalarsHaveIndependentCopies()
    {
        var port = new IntOrString();
        var copy = KubeDeepCopyHelper.DeepCopy(port);
        Assert.NotNull(copy);
        Assert.NotSame(port, copy);
        Assert.Null(copy.Value);
        var zero = new ResourceQuantity("0");
        Assert.Equal(zero, KubeDeepCopyHelper.DeepCopy(zero));
        // This KubernetesClient version has no public parameterless quantity constructor.
        var unset = (ResourceQuantity)RuntimeHelpers.GetUninitializedObject(typeof(ResourceQuantity));
        Assert.NotNull(KubeDeepCopyHelper.DeepCopy(unset));
    }
}
