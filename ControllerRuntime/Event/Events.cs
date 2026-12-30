namespace ControllerRuntime.Event;

/// <summary>
/// Event raised when a Kubernetes object is created.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/event.TypedCreateEvent.
/// </summary>
public readonly record struct CreateEvent<T>(T Object);

/// <summary>
/// Event raised when a Kubernetes object is updated.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/event.TypedUpdateEvent.
/// </summary>
public readonly record struct UpdateEvent<T>(T ObjectOld, T ObjectNew);

/// <summary>
/// Event raised when a Kubernetes object is deleted.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/event.TypedDeleteEvent.
/// </summary>
public readonly record struct DeleteEvent<T>(T Object, bool DeleteStateUnknown = false);

/// <summary>
/// Generic event injected manually (for example via <see cref="ControllerRuntime.Source.ChannelSource{T}"/>).
/// Mirrors sigs.k8s.io/controller-runtime/pkg/event.TypedGenericEvent.
/// </summary>
public readonly record struct GenericEvent<T>(T Object);
