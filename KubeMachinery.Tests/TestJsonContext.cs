using System.Text.Json.Serialization;

namespace KubeMachinery.Tests;

[JsonSerializable(typeof(Memcached))]
internal partial class TestJsonContext : JsonSerializerContext;
