using KubeMachinery.Serialization;

namespace ControllerRuntime.Tests;

internal static class WireFixture
{
    public static async Task<string> ReadJsonAsync(HttpContent content, CancellationToken token) =>
        content.Headers.ContentType?.MediaType == KubeMediaTypes.Protobuf
            ? KubeProtobufSerializer.DecodeToJsonString(await content.ReadAsByteArrayAsync(token))
            : await content.ReadAsStringAsync(token);
}
