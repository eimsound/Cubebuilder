using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using KubeMachinery.Meta;

namespace ControllerRuntime.Client;

// resource.ParseQuantity and Quantity.MarshalJSON (apimachinery v0.38).
// SSA compares the marshaled strings, including the original suffix family.
internal static class QuantityWireFormat
{
    private static readonly string[] DecimalSuffixes = ["n", "u", "m", "", "k", "M", "G", "T", "P", "E"];
    private static readonly string[] BinarySuffixes = ["", "Ki", "Mi", "Gi", "Ti", "Pi", "Ei"];

    internal static string Canonical(JsonNode value)
    {
        var text = value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>().Trim(),
            JsonValueKind.Number => value.ToJsonString(),
            _ => ""
        };
        if (text.Length == 0) throw Invalid();

        var negative = text[0] == '-';
        int start = text[0] is '-' or '+' ? 1 : 0, end = start;
        while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
        var integer = text.AsSpan(start, end - start);
        var whole = integer.TrimStart('0');
        ReadOnlySpan<char> fraction = default;
        if (end < text.Length && text[end] == '.')
        {
            var point = ++end;
            while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
            fraction = text.AsSpan(point, end - point);
        }

        var suffix = text[end..];
        var binary = Math.Max(0, Array.IndexOf(BinarySuffixes, suffix));
        var si = Array.IndexOf(DecimalSuffixes, suffix);
        var scientific = binary == 0 && si < 0;
        long exponent = binary > 0 ? 0 : (si - 3) * 3;
        if (scientific && (suffix.Length < 2 || suffix[0] is not ('e' or 'E') ||
            !long.TryParse(suffix.AsSpan(1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent)))
            throw Invalid();

        var digits = string.Concat(whole.IsEmpty ? "0" : whole, fraction);
        var significant = digits.AsSpan().TrimStart('0');
        // ParseQuantity retains the narrowed exponent for zero, including
        // its effect on whether a missing mantissa takes the fast path.
        var narrowed = unchecked((int)exponent);
        if (significant.IsEmpty) exponent = narrowed;
        var scale = Math.Clamp(Math.Clamp(exponent, int.MinValue, 2L * int.MaxValue) - fraction.Length,
            int.MinValue, int.MaxValue);

        // The int64 fast path caches some inputs verbatim (e.g. "1e+3").
        // Preserve this even when another spelling has the same numeric value.
        var fastBinary = binary > 0 && fraction.IsEmpty && digits.Length + 3 * binary <= 14;
        var fastDecimal = binary == 0 && digits.Length <= 19 && scale >= -9;
        if (!significant.IsEmpty && narrowed == int.MinValue &&
            (fraction.IsEmpty || digits.Length > 19 ||
             !long.TryParse(negative ? "-" + digits : digits, CultureInfo.InvariantCulture, out _)))
            throw Invalid();
        if (significant.IsEmpty)
        {
            if (integer.IsEmpty && fraction.IsEmpty && !fastBinary && !fastDecimal) throw Invalid();
            return "0";
        }
        if (fastDecimal && digits.Length < 19 && scale % 3 == 0 && digits[0] != '0' &&
            !digits.EndsWith("000", StringComparison.Ordinal)) return text;
        if (fastBinary && (long.Parse(digits, CultureInfo.InvariantCulture) & 7) != 0) return text;

        // decFromDigits bounds precision before applying the suffix. Both
        // significant-digit and sub-nanounit rounding are away from zero.
        int keep = Math.Min(significant.Length, binary > 0 ? 70 : 29);
        var amount = BigInteger.Parse(significant[..keep], CultureInfo.InvariantCulture);
        if (significant[keep..].ContainsAnyExcept('0')) amount++;
        scale = Math.Min(int.MaxValue, scale + significant.Length - keep);
        amount <<= 10 * binary;
        if (scale < -9)
        {
            // No power proportional to an untrusted exponent is needed.
            var divisor = BigInteger.Pow(10, (int)Math.Min(90, -9 - scale));
            amount = (amount + divisor - 1) / divisor;
            scale = -9;
        }

        var sign = negative ? "-" : "";
        if (binary > 0)
        {
            // Positive scales here imply more than 70 integer digits.
            if (scale > 0) return sign + long.MaxValue.ToString(CultureInfo.InvariantCulture);
            var unit = BigInteger.Pow(10, (int)-scale);
            amount = BigInteger.Min(amount, long.MaxValue * unit);
            if (amount >= 1024 * unit && amount % unit == 0)
            {
                amount /= unit;
                var power = 0;
                while (amount % 1024 == 0)
                {
                    amount /= 1024;
                    power++;
                }
                return sign + amount.ToString(CultureInfo.InvariantCulture) + BinarySuffixes[power];
            }
        }

        // Canonical decimal exponents are multiples of three.
        while (scale % 3 != 0)
        {
            amount *= 10;
            scale--;
        }
        while (amount % 1000 == 0 && scale <= int.MaxValue - 3)
        {
            amount /= 1000;
            scale += 3;
        }
        var unitSuffix = scale == 0 ? "" : scientific || scale > 18
            ? "e" + scale.ToString(CultureInfo.InvariantCulture)
            : DecimalSuffixes[(int)(scale / 3) + 3];
        return sign + amount.ToString(CultureInfo.InvariantCulture) + unitSuffix;

        static KubeApiException Invalid() => KubeApiException.Invalid("Invalid Kubernetes resource.Quantity.");
    }
}
