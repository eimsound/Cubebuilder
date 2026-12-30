using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Core.Plugin;

/// <summary>
/// Result of executing an external command via <see cref="PluginUtil.RunCommandAsync"/>.
/// </summary>
public sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Succeeded => ExitCode == 0;

    public void EnsureSuccess(string commandDescription = "command")
    {
        if (!Succeeded)
        {
            throw new InvalidOperationException(
                $"Command '{commandDescription}' failed with exit code {ExitCode}: {StandardError}".Trim());
        }
    }
}

/// <summary>
/// Port of Kubebuilder's <c>pkg/plugin/util</c> helpers, operating cleanly through <see cref="IFileSystem"/>.
/// </summary>
public static class PluginUtil
{
    private const string LowercaseAlphabet = "abcdefghijklmnopqrstuvwxyz";

    /// <summary>
    /// Searches for <paramref name="target"/> in the file at <paramref name="path"/> and inserts <paramref name="code"/> immediately after it.
    /// </summary>
    public static void InsertCode(IFileSystem fs, string path, string target, string code)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(target);
        ArgumentNullException.ThrowIfNull(code);

        var content = fs.ReadAllText(path);
        var usesCrLf = UsesCrLf(content);
        var normalizedContent = NormalizeLf(content);
        var normalizedTarget = NormalizeLf(target);
        var normalizedCode = NormalizeLf(code);

        var idx = normalizedContent.IndexOf(normalizedTarget, StringComparison.Ordinal);
        if (idx < 0)
        {
            throw new InvalidOperationException($"Target string '{target}' not found in '{path}'.");
        }

        var insertPos = idx + normalizedTarget.Length;
        var updated = normalizedContent[..insertPos] + normalizedCode + normalizedContent[insertPos..];
        fs.WriteAllText(path, RestoreLineEndings(updated, usesCrLf));
    }

    /// <summary>
    /// Inserts <paramref name="code"/> after <paramref name="target"/> only if <paramref name="code"/> does not already exist in the file.
    /// </summary>
    public static void InsertCodeIfNotExist(IFileSystem fs, string path, string target, string code)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(target);
        ArgumentNullException.ThrowIfNull(code);

        var content = fs.ReadAllText(path);
        if (NormalizeLf(content).Contains(NormalizeLf(code), StringComparison.Ordinal))
        {
            return;
        }

        InsertCode(fs, path, target, code);
    }

    /// <summary>
    /// Appends <paramref name="code"/> to the end of the file if it does not already exist.
    /// </summary>
    public static void AppendCodeIfNotExist(IFileSystem fs, string path, string code)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(code);

        var content = fs.ReadAllText(path);
        var usesCrLf = UsesCrLf(content);
        var normalizedContent = NormalizeLf(content);
        var normalizedCode = NormalizeLf(code);
        if (normalizedContent.Contains(normalizedCode, StringComparison.Ordinal))
        {
            return;
        }

        fs.WriteAllText(path, RestoreLineEndings(normalizedContent + normalizedCode, usesCrLf));
    }

    /// <summary>
    /// Replaces all occurrences of <paramref name="oldValue"/> with <paramref name="newValue"/> in the file at <paramref name="path"/>.
    /// Throws if <paramref name="oldValue"/> is not found.
    /// </summary>
    public static void ReplaceInFile(IFileSystem fs, string path, string oldValue, string newValue)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(oldValue);
        ArgumentNullException.ThrowIfNull(newValue);

        var original = fs.ReadAllText(path);
        var content = NormalizeLf(original);
        oldValue = NormalizeLf(oldValue);
        newValue = NormalizeLf(newValue);
        if (!content.Contains(oldValue, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Unable to find '{oldValue}' to replace in '{path}'.");
        }

        var updated = content.Replace(oldValue, newValue, StringComparison.Ordinal);
        fs.WriteAllText(path, RestoreLineEndings(updated, UsesCrLf(original)));
    }

    /// <summary>
    /// Replaces only the first occurrence of <paramref name="oldValue"/> with <paramref name="newValue"/> in the file at <paramref name="path"/>.
    /// Throws if <paramref name="oldValue"/> is not found.
    /// </summary>
    public static void ReplaceOnce(IFileSystem fs, string path, string oldValue, string newValue)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(oldValue);
        ArgumentNullException.ThrowIfNull(newValue);

        var original = fs.ReadAllText(path);
        var content = NormalizeLf(original);
        oldValue = NormalizeLf(oldValue);
        newValue = NormalizeLf(newValue);
        var idx = content.IndexOf(oldValue, StringComparison.Ordinal);
        if (idx < 0)
        {
            throw new InvalidOperationException($"Unable to find '{oldValue}' to replace in '{path}'.");
        }

        var updated = content[..idx] + newValue + content[(idx + oldValue.Length)..];
        fs.WriteAllText(path, RestoreLineEndings(updated, UsesCrLf(original)));
    }

    /// <summary>
    /// Replaces all regex matches of <paramref name="pattern"/> with <paramref name="replacement"/> in the file at <paramref name="path"/>.
    /// </summary>
    public static void ReplaceRegexInFile(IFileSystem fs, string path, string pattern, string replacement)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        ArgumentNullException.ThrowIfNull(replacement);

        var regex = new Regex(NormalizeLf(pattern), RegexOptions.CultureInvariant);
        var original = fs.ReadAllText(path);
        var content = NormalizeLf(original);
        var updated = regex.Replace(content, NormalizeLf(replacement));
        if (string.Equals(updated, content, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Pattern '{pattern}' did not match any content in '{path}'.");
        }

        fs.WriteAllText(path, RestoreLineEndings(updated, UsesCrLf(original)));
    }

    /// <summary>
    /// Searches for <paramref name="target"/> in the file and strips <paramref name="prefix"/> from the start of each line in the matched block.
    /// </summary>
    public static void UncommentCode(IFileSystem fs, string path, string target, string prefix)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(target);
        ArgumentNullException.ThrowIfNull(prefix);

        var content = fs.ReadAllText(path);
        var usesCrLf = UsesCrLf(content);
        var normalizedContent = NormalizeLf(content);
        var normalizedTarget = NormalizeLf(target);

        var idx = normalizedContent.IndexOf(normalizedTarget, StringComparison.Ordinal);
        if (idx < 0)
        {
            throw new InvalidOperationException($"Unable to find code '{target}' to uncomment in '{path}'.");
        }

        var lines = normalizedTarget.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith(prefix, StringComparison.Ordinal))
            {
                lines[i] = lines[i][prefix.Length..];
            }
        }

        var uncommented = string.Join('\n', lines);
        var updated = normalizedContent[..idx] + uncommented + normalizedContent[(idx + normalizedTarget.Length)..];
        fs.WriteAllText(path, RestoreLineEndings(updated, usesCrLf));
    }

    /// <summary>
    /// Searches for <paramref name="target"/> in the file and prepends <paramref name="prefix"/> to each line in the matched block.
    /// </summary>
    public static void CommentCode(IFileSystem fs, string path, string target, string prefix)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(target);
        ArgumentNullException.ThrowIfNull(prefix);

        var content = fs.ReadAllText(path);
        var usesCrLf = UsesCrLf(content);
        var normalizedContent = NormalizeLf(content);
        var normalizedTarget = NormalizeLf(target);

        var idx = normalizedContent.IndexOf(normalizedTarget, StringComparison.Ordinal);
        if (idx < 0)
        {
            throw new InvalidOperationException($"Unable to find code '{target}' to comment in '{path}'.");
        }

        var lines = normalizedTarget.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i == lines.Length - 1 && lines[i].Length == 0)
            {
                break;
            }

            lines[i] = prefix + lines[i];
        }

        var commented = string.Join('\n', lines);
        var updated = normalizedContent[..idx] + commented + normalizedContent[(idx + normalizedTarget.Length)..];
        fs.WriteAllText(path, RestoreLineEndings(updated, usesCrLf));
    }

    /// <summary>
    /// Checks whether the file at <paramref name="path"/> contains <paramref name="text"/>.
    /// </summary>
    public static bool HasFileContentWith(IFileSystem fs, string path, string text)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(text);

        var content = fs.ReadAllText(path);
        return NormalizeLf(content).Contains(NormalizeLf(text), StringComparison.Ordinal);
    }

    /// <summary>
    /// Generates a cryptographically random lowercase alphabetic identifier (default 4 chars, matching Kubebuilder's RandomSuffix).
    /// </summary>
    public static string GetRandomName(int length = 4)
    {
        if (length <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "Length must be positive.");
        }

        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = LowercaseAlphabet[RandomNumberGenerator.GetInt32(LowercaseAlphabet.Length)];
        }

        return new string(chars);
    }

    /// <summary>
    /// Executes an external process asynchronously, capturing stdout, stderr, and exit code.
    /// </summary>
    public static async Task<CommandResult> RunCommandAsync(
        string command,
        IEnumerable<string>? args = null,
        string? workingDirectory = null,
        IDictionary<string, string?>? environment = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);

        var psi = new ProcessStartInfo
        {
            FileName = command,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            psi.WorkingDirectory = workingDirectory;
        }

        if (args is not null)
        {
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }
        }

        if (environment is not null)
        {
            foreach (var (key, val) in environment)
            {
                if (val is null)
                {
                    psi.Environment.Remove(key);
                }
                else
                {
                    psi.Environment[key] = val;
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        using var process = new Process { StartInfo = psi };
        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return new CommandResult(process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Process may have already exited between check and Kill.
            }

            try
            {
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            }
            catch
            {
                // Ignore cancellation or pipe-close errors after process termination.
            }

            throw;
        }
    }

    private static bool UsesCrLf(string text) =>
        text.AsSpan().Count("\r\n") > text.AsSpan().Count('\n') / 2;

    private static string NormalizeLf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string RestoreLineEndings(string lfText, bool usesCrLf) =>
        usesCrLf ? lfText.Replace("\n", "\r\n", StringComparison.Ordinal) : lfText;
}
