using System.Text.RegularExpressions;

namespace KubeMachinery.Validation;

/// <summary>
/// Port of k8s.io/apimachinery/pkg/util/validation for DNS labels, subdomains, qualified names, labels, and ports.
/// </summary>
public static partial class KubeValidation
{
    public const int Dns1123LabelMaxLength = 63;
    public const int Dns1123SubdomainMaxLength = 253;
    public const int Dns1035LabelMaxLength = 63;
    public const int QualifiedNameMaxLength = 63;
    public const int LabelValueMaxLength = 63;

    [GeneratedRegex("\\A[a-z0-9]([-a-z0-9]*[a-z0-9])?\\z", RegexOptions.Compiled)]
    private static partial Regex Dns1123LabelRegex();

    [GeneratedRegex("\\A[a-z0-9]([-a-z0-9]*[a-z0-9])?(\\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*\\z", RegexOptions.Compiled)]
    private static partial Regex Dns1123SubdomainRegex();

    [GeneratedRegex("\\A[a-z]([-a-z0-9]*[a-z0-9])?\\z", RegexOptions.Compiled)]
    private static partial Regex Dns1035LabelRegex();

    [GeneratedRegex("\\A([A-Za-z0-9][-A-Za-z0-9_.]*)?[A-Za-z0-9]\\z", RegexOptions.Compiled)]
    private static partial Regex QualifiedNameRegex();

    [GeneratedRegex("\\A(([A-Za-z0-9][-A-Za-z0-9_.]*)?[A-Za-z0-9])?\\z", RegexOptions.Compiled)]
    private static partial Regex LabelValueRegex();

    [GeneratedRegex("\\A[a-z0-9]([-a-z0-9]*[a-z0-9])?\\z", RegexOptions.Compiled)]
    private static partial Regex PortNameRegex();

    public static IReadOnlyList<string> IsDns1123Label(string? value)
    {
        var errors = new List<string>();
        if (string.IsNullOrEmpty(value))
        {
            errors.Add("must be non-empty");
            return errors;
        }

        if (value.Length > Dns1123LabelMaxLength)
        {
            errors.Add($"must be no more than {Dns1123LabelMaxLength} characters");
        }

        if (!Dns1123LabelRegex().IsMatch(value))
        {
            errors.Add("a lowercase RFC 1123 label must consist of lower case alphanumeric characters or '-', and must start and end with an alphanumeric character");
        }

        return errors;
    }

    public static IReadOnlyList<string> IsDns1123Subdomain(string? value)
    {
        var errors = new List<string>();
        if (string.IsNullOrEmpty(value))
        {
            errors.Add("must be non-empty");
            return errors;
        }

        if (value.Length > Dns1123SubdomainMaxLength)
        {
            errors.Add($"must be no more than {Dns1123SubdomainMaxLength} characters");
        }

        if (!Dns1123SubdomainRegex().IsMatch(value))
        {
            errors.Add("a lowercase RFC 1123 subdomain must consist of lower case alphanumeric characters, '-' or '.', and must start and end with an alphanumeric character");
        }

        return errors;
    }

    public static IReadOnlyList<string> IsDns1035Label(string? value)
    {
        var errors = new List<string>();
        if (string.IsNullOrEmpty(value))
        {
            errors.Add("must be non-empty");
            return errors;
        }

        if (value.Length > Dns1035LabelMaxLength)
        {
            errors.Add($"must be no more than {Dns1035LabelMaxLength} characters");
        }

        if (!Dns1035LabelRegex().IsMatch(value))
        {
            errors.Add("a DNS-1035 label must consist of lower case alphanumeric characters or '-', start with an alphabetic character, and end with an alphanumeric character");
        }

        return errors;
    }

    public static IReadOnlyList<string> IsQualifiedName(string? value)
    {
        var errors = new List<string>();
        if (string.IsNullOrEmpty(value))
        {
            errors.Add("name part must be non-empty");
            return errors;
        }

        var parts = value.Split('/');
        string name;
        switch (parts.Length)
        {
            case 1:
                name = parts[0];
                break;
            case 2:
                var prefix = parts[0];
                name = parts[1];
                if (string.IsNullOrEmpty(prefix))
                {
                    errors.Add("prefix part must be non-empty");
                }
                else
                {
                    foreach (var err in IsDns1123Subdomain(prefix))
                    {
                        errors.Add($"prefix part {err}");
                    }
                }
                break;
            default:
                errors.Add("a qualified name must consist of alphanumeric characters, '-', '_' or '.', with an optional DNS subdomain prefix and '/'");
                return errors;
        }

        if (string.IsNullOrEmpty(name))
        {
            errors.Add("name part must be non-empty");
        }
        else if (name.Length > QualifiedNameMaxLength)
        {
            errors.Add($"name part must be no more than {QualifiedNameMaxLength} characters");
        }

        if (!string.IsNullOrEmpty(name) && !QualifiedNameRegex().IsMatch(name))
        {
            errors.Add("name part must consist of alphanumeric characters, '-', '_' or '.', and must start and end with an alphanumeric character");
        }

        return errors;
    }

    public static IReadOnlyList<string> IsValidLabelValue(string? value)
    {
        var errors = new List<string>();
        if (value is null)
        {
            return errors;
        }

        if (value.Length > LabelValueMaxLength)
        {
            errors.Add($"must be no more than {LabelValueMaxLength} characters");
        }

        if (!LabelValueRegex().IsMatch(value))
        {
            errors.Add("a valid label must be an empty string or consist of alphanumeric characters, '-', '_' or '.', and must start and end with an alphanumeric character");
        }

        return errors;
    }

    public static IReadOnlyList<string> IsValidPortNum(int port)
    {
        if (port is >= 1 and <= 65535)
        {
            return [];
        }

        return ["must be between 1 and 65535, inclusive"];
    }

    public static IReadOnlyList<string> IsValidPortName(string? port)
    {
        var errors = new List<string>();
        if (string.IsNullOrEmpty(port) || port.Length > 15)
        {
            errors.Add("must be between 1 and 15 characters");
        }

        if (!string.IsNullOrEmpty(port))
        {
            if (!PortNameRegex().IsMatch(port))
            {
                errors.Add("must contain only lowercase alphanumeric characters or '-' and start/end with alphanumeric");
            }

            if (!port.Any(c => c is >= 'a' and <= 'z'))
            {
                errors.Add("must contain at least one letter [a-z]");
            }

            if (port.Contains("--", StringComparison.Ordinal))
            {
                errors.Add("must not contain consecutive hyphens");
            }
        }

        return errors;
    }
}
