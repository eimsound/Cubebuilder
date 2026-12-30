using System.Globalization;
using System.Text;
using KubeMachinery.Meta;

namespace ControllerRuntime.Client;

internal static class FieldManager
{
    // Go's unicode.IsPrint includes ASCII space and categories L, M, N, P and S.
    internal static void Validate(string? name)
    {
        if (string.IsNullOrEmpty(name)) return;
        if (Encoding.UTF8.GetByteCount(name) > 128)
            throw KubeApiException.Invalid("fieldManager cannot exceed 128 UTF-8 bytes.");

        for (var i = 0; i < name.Length;)
        {
            if (!Rune.TryGetRuneAt(name, i, out var rune) ||
                rune.Value != ' ' && Rune.GetUnicodeCategory(rune) is
                    UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or
                    UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned)
                throw KubeApiException.Invalid($"fieldManager contains a non-printable character at offset {i}.");
            i += rune.Utf16SequenceLength;
        }
    }
}
