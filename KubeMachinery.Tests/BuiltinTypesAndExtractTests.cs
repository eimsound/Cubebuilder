using System.Text.Json.Nodes;
using k8s;
using k8s.Models;
using KubeMachinery.Apply.Builtins.Apiextensions.V1;
using KubeMachinery.Apply.Builtins.Apps.V1;
using KubeMachinery.Apply.Builtins.Core.V1;
using KubeMachinery.Apply.Builtins.Networking.V1beta1;
using KubeMachinery.Meta;
using KubeMachinery.Models.Builtins.Networking.V1beta1;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;
using Claim = KubeMachinery.Apply.Builtins.Resource.V1.ResourceClaimApplyConfiguration;

namespace KubeMachinery.Tests;

public sealed class BuiltinTypesAndExtractTests
{
    // Snapshot of the external kinds in client-go v0.38.0 plus apiextensions,
    // admission, discovery, imagepolicy, meta and aggregated APIs.
    private const string Kinds = """
        v1 APIGroup APIGroupList APIResourceList APIVersions Binding ComponentStatus ComponentStatusList ConfigMap ConfigMapList Endpoints EndpointsList Event EventList LimitRange LimitRangeList List Namespace NamespaceList Node NodeList NodeProxyOptions PersistentVolume PersistentVolumeClaim PersistentVolumeClaimList PersistentVolumeList Pod PodAttachOptions PodExecOptions PodList PodLogOptions PodPortForwardOptions PodProxyOptions PodTemplate PodTemplateList RangeAllocation ReplicationController ReplicationControllerList ResourceQuota ResourceQuotaList Secret SecretList SerializedReference Service ServiceAccount ServiceAccountList ServiceList ServiceProxyOptions Status
        admission.k8s.io/v1 AdmissionReview
        admission.k8s.io/v1beta1 AdmissionReview
        admissionregistration.k8s.io/v1 MutatingAdmissionPolicy MutatingAdmissionPolicyBinding MutatingAdmissionPolicyBindingList MutatingAdmissionPolicyList MutatingWebhookConfiguration MutatingWebhookConfigurationList ValidatingAdmissionPolicy ValidatingAdmissionPolicyBinding ValidatingAdmissionPolicyBindingList ValidatingAdmissionPolicyList ValidatingWebhookConfiguration ValidatingWebhookConfigurationList
        admissionregistration.k8s.io/v1alpha1 MutatingAdmissionPolicy MutatingAdmissionPolicyBinding MutatingAdmissionPolicyBindingList MutatingAdmissionPolicyList ValidatingAdmissionPolicy ValidatingAdmissionPolicyBinding ValidatingAdmissionPolicyBindingList ValidatingAdmissionPolicyList
        admissionregistration.k8s.io/v1beta1 MutatingAdmissionPolicy MutatingAdmissionPolicyBinding MutatingAdmissionPolicyBindingList MutatingAdmissionPolicyList MutatingWebhookConfiguration MutatingWebhookConfigurationList ValidatingAdmissionPolicy ValidatingAdmissionPolicyBinding ValidatingAdmissionPolicyBindingList ValidatingAdmissionPolicyList ValidatingWebhookConfiguration ValidatingWebhookConfigurationList
        apidiscovery.k8s.io/v2 APIGroupDiscovery APIGroupDiscoveryList
        apidiscovery.k8s.io/v2beta1 APIGroupDiscovery APIGroupDiscoveryList
        apiextensions.k8s.io/v1 ConversionReview CustomResourceDefinition CustomResourceDefinitionList
        apiextensions.k8s.io/v1beta1 ConversionReview CustomResourceDefinition CustomResourceDefinitionList
        apiregistration.k8s.io/v1 APIService APIServiceList
        apps/v1 ControllerRevision ControllerRevisionList DaemonSet DaemonSetList Deployment DeploymentList ReplicaSet ReplicaSetList StatefulSet StatefulSetList
        apps/v1beta1 ControllerRevision ControllerRevisionList Deployment DeploymentList DeploymentRollback Scale StatefulSet StatefulSetList
        apps/v1beta2 ControllerRevision ControllerRevisionList DaemonSet DaemonSetList Deployment DeploymentList ReplicaSet ReplicaSetList Scale StatefulSet StatefulSetList
        authentication.k8s.io/v1 SelfSubjectReview TokenRequest TokenReview
        authentication.k8s.io/v1alpha1 SelfSubjectReview
        authentication.k8s.io/v1beta1 SelfSubjectReview TokenReview
        authorization.k8s.io/v1 LocalSubjectAccessReview SelfSubjectAccessReview SelfSubjectRulesReview SubjectAccessReview
        authorization.k8s.io/v1alpha1 AuthorizationConditionsReview
        authorization.k8s.io/v1beta1 LocalSubjectAccessReview SelfSubjectAccessReview SelfSubjectRulesReview SubjectAccessReview
        autoscaling/v1 HorizontalPodAutoscaler HorizontalPodAutoscalerList Scale
        autoscaling/v2 HorizontalPodAutoscaler HorizontalPodAutoscalerList
        batch/v1 CronJob CronJobList Job JobList
        batch/v1beta1 CronJob CronJobList
        certificates.k8s.io/v1 CertificateSigningRequest CertificateSigningRequestList ClusterTrustBundle ClusterTrustBundleList PodCertificateRequest PodCertificateRequestList
        certificates.k8s.io/v1alpha1 ClusterTrustBundle ClusterTrustBundleList
        certificates.k8s.io/v1beta1 CertificateSigningRequest CertificateSigningRequestList ClusterTrustBundle ClusterTrustBundleList PodCertificateRequest PodCertificateRequestList
        coordination.k8s.io/v1 Lease LeaseList
        coordination.k8s.io/v1alpha2 LeaseCandidate LeaseCandidateList
        coordination.k8s.io/v1beta1 Lease LeaseCandidate LeaseCandidateList LeaseList
        discovery.k8s.io/v1 EndpointSlice EndpointSliceList
        discovery.k8s.io/v1beta1 EndpointSlice EndpointSliceList
        events.k8s.io/v1 Event EventList
        events.k8s.io/v1beta1 Event EventList
        extensions/v1beta1 DaemonSet DaemonSetList Deployment DeploymentList DeploymentRollback Ingress IngressList NetworkPolicy NetworkPolicyList ReplicaSet ReplicaSetList Scale
        flowcontrol.apiserver.k8s.io/v1 FlowSchema FlowSchemaList PriorityLevelConfiguration PriorityLevelConfigurationList
        flowcontrol.apiserver.k8s.io/v1beta1 FlowSchema FlowSchemaList PriorityLevelConfiguration PriorityLevelConfigurationList
        flowcontrol.apiserver.k8s.io/v1beta2 FlowSchema FlowSchemaList PriorityLevelConfiguration PriorityLevelConfigurationList
        flowcontrol.apiserver.k8s.io/v1beta3 FlowSchema FlowSchemaList PriorityLevelConfiguration PriorityLevelConfigurationList
        imagepolicy.k8s.io/v1alpha1 ImageReview
        internal.apiserver.k8s.io/v1alpha1 StorageVersion StorageVersionList
        lifecycle.k8s.io/v1alpha1 Eviction EvictionList EvictionRequest EvictionRequestList
        meta.k8s.io/v1 PartialObjectMetadata PartialObjectMetadataList Status Table TableOptions
        meta.k8s.io/v1beta1 PartialObjectMetadata PartialObjectMetadataList Table TableOptions
        networking.k8s.io/v1 IPAddress IPAddressList Ingress IngressClass IngressClassList IngressList NetworkPolicy NetworkPolicyList ServiceCIDR ServiceCIDRList
        networking.k8s.io/v1beta1 IPAddress IPAddressList Ingress IngressClass IngressClassList IngressList ServiceCIDR ServiceCIDRList
        node.k8s.io/v1 RuntimeClass RuntimeClassList
        node.k8s.io/v1alpha1 RuntimeClass RuntimeClassList
        node.k8s.io/v1beta1 RuntimeClass RuntimeClassList
        policy/v1 Eviction PodDisruptionBudget PodDisruptionBudgetList
        policy/v1beta1 Eviction PodDisruptionBudget PodDisruptionBudgetList
        rbac.authorization.k8s.io/v1 ClusterRole ClusterRoleBinding ClusterRoleBindingList ClusterRoleList Role RoleBinding RoleBindingList RoleList
        rbac.authorization.k8s.io/v1alpha1 ClusterRole ClusterRoleBinding ClusterRoleBindingList ClusterRoleList Role RoleBinding RoleBindingList RoleList
        rbac.authorization.k8s.io/v1beta1 ClusterRole ClusterRoleBinding ClusterRoleBindingList ClusterRoleList Role RoleBinding RoleBindingList RoleList
        resource.k8s.io/v1 DeviceClass DeviceClassList DeviceTaintRule DeviceTaintRuleList ResourceClaim ResourceClaimList ResourceClaimTemplate ResourceClaimTemplateList ResourceSlice ResourceSliceList
        resource.k8s.io/v1alpha3 DeviceTaintRule DeviceTaintRuleList ResourcePoolStatusRequest ResourcePoolStatusRequestList
        resource.k8s.io/v1beta1 DeviceClass DeviceClassList ResourceClaim ResourceClaimList ResourceClaimTemplate ResourceClaimTemplateList ResourceSlice ResourceSliceList
        resource.k8s.io/v1beta2 DeviceClass DeviceClassList DeviceTaintRule DeviceTaintRuleList ResourceClaim ResourceClaimList ResourceClaimTemplate ResourceClaimTemplateList ResourceSlice ResourceSliceList
        scheduling.k8s.io/v1 PriorityClass PriorityClassList
        scheduling.k8s.io/v1alpha3 CompositePodGroup CompositePodGroupList PodGroup PodGroupList Workload WorkloadList
        scheduling.k8s.io/v1beta1 CompositePodGroup CompositePodGroupList PodGroup PodGroupList PriorityClass PriorityClassList Workload WorkloadList
        storage.k8s.io/v1 CSIDriver CSIDriverList CSINode CSINodeList CSIStorageCapacity CSIStorageCapacityList StorageClass StorageClassList VolumeAttachment VolumeAttachmentList VolumeAttributesClass VolumeAttributesClassList
        storage.k8s.io/v1alpha1 CSIStorageCapacity CSIStorageCapacityList VolumeAttachment VolumeAttachmentList VolumeAttributesClass VolumeAttributesClassList
        storage.k8s.io/v1beta1 CSIDriver CSIDriverList CSINode CSINodeList CSIStorageCapacity CSIStorageCapacityList StorageClass StorageClassList VolumeAttachment VolumeAttachmentList VolumeAttributesClass VolumeAttributesClassList
        storagemigration.k8s.io/v1 StorageVersionMigration StorageVersionMigrationList
        storagemigration.k8s.io/v1beta1 StorageVersionMigration StorageVersionMigrationList
        """;

    [Fact]
    public void ExternalSchemeMatchesUpstream()
    {
        var known = Scheme.CreateDefault().AllKnownTypes;
        var expected = new HashSet<GroupVersionKind>();
        foreach (var line in Kinds.Split('\n'))
        {
            var row = line.Trim().Split(' ');
            var version = GroupVersion.Parse(row[0]);
            foreach (var kind in row.Skip(1)) expected.Add(version.WithKind(kind));
            if (row[0] is "meta.k8s.io/v1beta1" or "apidiscovery.k8s.io/v2beta1") continue;
            foreach (var kind in new[] { "WatchEvent", "CreateOptions", "DeleteOptions", "ListOptions", "GetOptions", "PatchOptions", "UpdateOptions" })
                expected.Add(version.WithKind(kind));
        }
        Assert.Equal(expected.Count, known.Count);
        Assert.All(expected, gvk => Assert.True(known.ContainsKey(gvk), gvk.ToString()));
    }

    [Fact]
    public void EveryResourceAndListRoundTrips()
    {
        var scheme = Scheme.CreateDefault();
        var codecs = new CodecFactory(scheme);
        var decoder = codecs.UniversalDeserializer();
        foreach (var entry in scheme.AllEntries)
        {
            var resource = entry.CreateInstance();
            resource.Metadata = new() { Name = "sample", Labels = new Dictionary<string, string> { ["team"] = "dev" } };
            var meta = KubeDeepCopyHelper.DeepCopy(resource.Metadata);
            Assert.NotSame(meta.Labels, resource.Metadata.Labels);
            Assert.Equal("dev", meta.Labels["team"]);
            Check(entry.Gvk, resource);
            if (entry.ListType is null) continue;
            var listGvk = entry.Gvk.GroupVersion.WithKind(entry.Gvk.Kind + "List");
            var list = scheme.New(listGvk);
            Assert.IsType(entry.ListType, list);
            Check(listGvk, list);
        }

        void Check(GroupVersionKind gvk, IKubernetesObject value)
        {
            value.ApiVersion = gvk.ApiVersion;
            value.Kind = gvk.Kind;
            var type = value.GetType();
            var expected = JsonNode.Parse(KubeJsonSerializer.Serialize(value, type));
            var copy = scheme.ConvertToVersion(value, gvk.GroupVersion);
            Assert.NotSame(copy, value);
            Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(KubeJsonSerializer.Serialize(copy, type))));
            foreach (var info in codecs.SupportedMediaTypes)
            {
                if (info.MediaType == KubeMediaTypes.Protobuf && !KubeProtobufSerializer.IsSupported(gvk)) continue;
                var decoded = decoder.Decode(info.Serializer.EncodeToBytes(value));
                Assert.Equal(gvk, decoded.ActualGvk);
                Assert.IsType(type, decoded.Object);
                if (decoded.Object is IKubernetesObject<V1ObjectMeta> obj)
                {
                    Assert.Equal("sample", obj.Metadata.Name);
                    Assert.Equal("dev", obj.Metadata.Labels["team"]);
                }
            }
        }
    }

    [Theory]
    [InlineData("policy/v1beta1", "PodDisruptionBudget", """{"status":{"disruptedPods":{"web":null}}}""")]
    [InlineData("apps/v1beta1", "Deployment", """
        {"spec":{"template":{"spec":{"podNetwork":"net","containers":[{"name":"web","hostCgroupNamespace":true,
        "securityContext":{"cgroupOptions":{"mountMode":"test"},"seccompProfile":{"oci":{"ref":"profile"}}}}]}}}}
        """)]
    public void HistoricalWireTypesPreserveFieldsFromGoFixtures(string apiVersion, string kind, string json)
    {
        var type = Scheme.CreateDefault().New(GroupVersionKind.FromApiVersionAndKind(apiVersion, kind)).GetType();
        var value = KubeJsonSerializer.Deserialize(json, type);
        var result = KubeJsonSerializer.Serialize(value, type);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(result)), result);
    }

    [Fact]
    public void HistoricalLeaseUsesSixFractionalDigits()
    {
        var lease = new Models.Builtins.Coordination.V1beta1.Lease
        {
            Spec = new() { RenewTime = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567) }
        };
        Assert.Equal("""{"spec":{"renewTime":"2026-01-02T03:04:05.123456Z"}}""", KubeJsonSerializer.Serialize(lease));
    }

    [Fact]
    public void TypedAndUnstructuredExtractOnlyOwnedFieldsAndAssociativeKeys()
    {
        const string source = """
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"demo","namespace":"apps",
              "labels":{"managed-by":"operator","team":"ops"},"managedFields":[
              {"manager":"operator","operation":"Apply","fieldsV1":{"f:metadata":{"f:labels":{"f:managed-by":{}}},
                "f:spec":{"f:template":{"f:spec":{"f:containers":{"k:{\"name\":\"web\"}":{"f:image":{}}}}}}}},
              {"manager":"ops","operation":"Apply","fieldsV1":{"f:metadata":{"f:labels":{"f:team":{}}}}},
              {"manager":"hpa","operation":"Apply","fieldsV1":{"f:spec":{"f:replicas":{}}}},
              {"manager":"hpa","operation":"Apply","subresource":"scale","fieldsV1":{"f:spec":{"f:replicas":{}}}},
              {"manager":"operator","operation":"Apply","subresource":"status","fieldsV1":{"f:status":{"f:readyReplicas":{}}}}
            ]},"spec":{"replicas":5,"template":{"spec":{"containers":[{"name":"web","image":"web:v1","args":["debug"]},
              {"name":"proxy","image":"proxy:v2"}]}}},"status":{"readyReplicas":3,"replicas":4}}
            """;
        var obj = KubeJsonSerializer.Deserialize<V1Deployment>(source)!;
        var dynamicObj = new UnstructuredObject(JsonNode.Parse(source)!.AsObject());
        var expected = JsonNode.Parse("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"demo","namespace":"apps","labels":{"managed-by":"operator"}},
             "spec":{"template":{"spec":{"containers":[{"name":"web","image":"web:v1"}]}}}}
            """);
        foreach (var result in new[] { DeploymentApplyConfiguration.Extract(obj, "operator"),
            DeploymentApplyConfiguration.Extract(dynamicObj, "operator"), DeploymentApplyConfiguration.ExtractFrom(obj, "operator", "") })
        {
            var json = KubeJsonSerializer.Serialize(result);
            Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(json)), json);
        }

        Assert.Equal(5, DeploymentApplyConfiguration.ExtractScale(obj, "hpa").Spec!.Replicas);
        Assert.Equal(5, DeploymentApplyConfiguration.ExtractScale(dynamicObj, "hpa").Spec!.Replicas);
        Assert.Equal(3, DeploymentApplyConfiguration.ExtractStatus(obj, "operator").Status!.ReadyReplicas);
        Assert.Equal(3, DeploymentApplyConfiguration.ExtractFrom(dynamicObj, "operator", "status").Status!.ReadyReplicas);
        var empty = DeploymentApplyConfiguration.Extract(obj, "unknown");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(KubeJsonSerializer.Serialize(empty)),
            JsonNode.Parse("""{"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"demo","namespace":"apps"}}""")));
        Assert.Throws<ArgumentNullException>("resource", () => DeploymentApplyConfiguration.Extract((V1Deployment)null!, "operator"));
        Assert.Throws<ArgumentNullException>("fieldManager", () => DeploymentApplyConfiguration.Extract(dynamicObj, null!));
    }

    [Fact]
    public void ExtractHandlesCoreClusterDraAndHistoricalModels()
    {
        static V1ObjectMeta Meta(string fields) => new()
        {
            Name = "demo", NamespaceProperty = "ns",
            ManagedFields = [new() { Manager = "m", Operation = "Apply", FieldsV1 = JsonNode.Parse(fields) }]
        };
        var pod = new V1Pod { Metadata = Meta("""{"f:spec":{"f:nodeName":{}}}"""), Spec = new() { NodeName = "worker" } };
        Assert.Equal("worker", PodApplyConfiguration.Extract(pod, "m").Spec!.NodeName);
        var crd = new V1CustomResourceDefinition { Metadata = Meta("""{"f:spec":{"f:group":{}}}"""), Spec = new() { Group = "example.io" } };
        var config = CustomResourceDefinitionApplyConfiguration.Extract(crd, "m");
        Assert.Null(config.Namespace);
        Assert.Equal("example.io", config.Spec!.Group);
        var claim = new Resourcev1ResourceClaim { Metadata = Meta("""{"f:metadata":{"f:labels":{"f:team":{}}}}""") };
        claim.Metadata.Labels = new Dictionary<string, string> { ["team"] = "ops" };
        Assert.Equal("ops", Claim.Extract(claim, "m").Metadata!.Labels!["team"]);
        var ingress = new Ingress { Metadata = Meta("""{"f:spec":{"f:ingressClassName":{}}}"""), Spec = new() { IngressClassName = "edge" } };
        var historical = IngressApplyConfiguration.Extract(ingress, "m");
        Assert.Equal("networking.k8s.io/v1beta1", historical.ApiVersion);
        Assert.Equal("edge", historical.Spec!.IngressClassName);
    }
}
