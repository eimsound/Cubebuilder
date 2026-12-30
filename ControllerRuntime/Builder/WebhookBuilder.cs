using ControllerRuntime.Conversion;
using ControllerRuntime.Manager;
using ControllerRuntime.Webhook;
using k8s;
using k8s.Models;
using KubeMachinery.Schema;

namespace ControllerRuntime.Builder;

/// <summary>
/// Non-generic entry point for configuring webhooks via <see cref="For{T}"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/builder.WebhookManagedBy.
/// </summary>
public sealed class WebhookBuilder
{
    private readonly IManager _manager;

    public WebhookBuilder(IManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;
    }

    public WebhookBuilder<T> For<T>() where T : class, IKubernetesObject<V1ObjectMeta> => new(_manager);
}

/// <summary>
/// Strongly-typed fluent builder registering mutating (defaulter), validating, and conversion webhooks
/// on the <see cref="IManager.WebhookServer"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/builder.WebhookBuilder.
/// </summary>
public sealed class WebhookBuilder<T>
    where T : class, IKubernetesObject<V1ObjectMeta>
{
    private readonly IManager _manager;
    private ICustomDefaulter<T>? _defaulter;
    private ICustomValidator<T>? _validator;
    private string? _defaulterCustomPath;
    private string? _validatorCustomPath;

    public WebhookBuilder(IManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;
    }

    public WebhookBuilder<T> WithDefaulter(ICustomDefaulter<T> defaulter)
    {
        ArgumentNullException.ThrowIfNull(defaulter);
        _defaulter = defaulter;
        return this;
    }

    public WebhookBuilder<T> WithValidator(ICustomValidator<T> validator)
    {
        ArgumentNullException.ThrowIfNull(validator);
        _validator = validator;
        return this;
    }

    public WebhookBuilder<T> WithDefaulterCustomPath(string path)
    {
        ValidateCustomPath(path);
        _defaulterCustomPath = path;
        return this;
    }

    public WebhookBuilder<T> WithValidatorCustomPath(string path)
    {
        ValidateCustomPath(path);
        _validatorCustomPath = path;
        return this;
    }

    public void Complete()
    {
        var gvk = _manager.Scheme.GetGvk<T>();
        var server = _manager.WebhookServer;

        if (_defaulter is not null)
        {
            var path = _defaulterCustomPath ?? GenerateMutatePath(gvk);
            server.Register(path, new DefaulterWebhookHandler<T>(_defaulter));
        }

        if (_validator is not null)
        {
            var path = _validatorCustomPath ?? GenerateValidatePath(gvk);
            server.Register(path, new ValidatorWebhookHandler<T>(_validator));
        }

        if (ConversionWebhookHandler.IsConvertibleType(_manager.Scheme, typeof(T)) && !server.IsRegistered("/convert"))
        {
            server.Register("/convert", new ConversionWebhookHandler(_manager.Scheme));
        }
    }

    public static string GenerateMutatePath(GroupVersionKind gvk) => KubeWebhookPaths.GenerateMutatePath(gvk);
    public static string GenerateValidatePath(GroupVersionKind gvk) => KubeWebhookPaths.GenerateValidatePath(gvk);

    private static void ValidateCustomPath(string path)
    {
        KubeWebhookPaths.ValidateCustomPath(path, nameof(path));
        if (string.Equals(path, "/convert", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The conversion endpoint is reserved.", nameof(path));
    }
}
