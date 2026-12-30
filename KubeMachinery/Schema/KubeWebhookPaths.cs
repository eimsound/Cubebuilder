using System.Text.RegularExpressions;

namespace KubeMachinery.Schema;

public static partial class KubeWebhookPaths
{
    public static string GenerateMutatePath(GroupVersionKind gvk) => GeneratePath("mutate", gvk);

    public static string GenerateValidatePath(GroupVersionKind gvk) => GeneratePath("validate", gvk);

    private static string GeneratePath(string operation, GroupVersionKind gvk)
    {
        var group = string.Equals(gvk.Group, "core", StringComparison.OrdinalIgnoreCase) ? string.Empty : gvk.Group;
        return $"/{operation}-{group.Replace('.', '-')}-{gvk.Version}-{gvk.Kind.ToLowerInvariant()}";
    }

    [GeneratedRegex(@"\A((/[a-zA-Z0-9-_]+)+|/)\z")]
    private static partial Regex CustomPathRegex();

    public static bool IsValidCustomPath(string? path) => path is not null && CustomPathRegex().IsMatch(path);

    public static void ValidateCustomPath(string path, string paramName = "path")
    {
        if (!IsValidCustomPath(path))
        {
            throw new ArgumentException($"Invalid webhook path '{path}'. Expected '/' or slash-separated alphanumeric, '-' or '_' segments.", paramName);
        }
    }
}
