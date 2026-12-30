namespace KubeMachinery.Annotations;

/// <summary>
/// Controls Server-Side Apply configuration generation for a CustomResource type or assembly
/// (equivalent to <c>+kubebuilder:ac:generate=true|false</c> and <c>+kubebuilder:ac:output:package=...</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, AllowMultiple = false, Inherited = false)]
public sealed class KubebuilderApplyConfigurationAttribute : Attribute
{
    private bool? _generate;

    public bool Generate
    {
        get => _generate ?? true;
        set => _generate = value;
    }

    public bool? GenerateValue => _generate;

    public string? OutputPackage { get; set; }
}
