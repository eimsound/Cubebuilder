using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ControllerTools.Markers;

/// <summary>
/// Parses Kubebuilder / Kubernetes marker comments (<c>// +kubebuilder:...</c>,
/// <c>/// +kubebuilder:...</c>, <c>// +optional</c>, <c>// +groupName=...</c>,
/// <c>// +versionName=...</c>) and XML documentation summaries from Roslyn syntax trivia.
/// </summary>
public static class MarkerCommentParser
{
    /// <summary>
    /// Attempts to parse a single source line or comment line as a Kubebuilder marker.
    /// Returns <see langword="null"/> if the line is not a marker comment.
    /// </summary>
    public static ParsedMarker? ParseLine(string line, string? filePath = null, int lineNumber = 0) =>
        ParseLine(line, filePath, lineNumber, isXmlDoc: line.AsSpan().TrimStart().StartsWith("///", StringComparison.Ordinal));

    private static ParsedMarker? ParseLine(string line, string? filePath, int lineNumber, bool isXmlDoc)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var trimmed = line.Trim();

        // Strip leading // or /// comment prefixes
        if (trimmed.StartsWith("///", StringComparison.Ordinal))
        {
            trimmed = trimmed[3..].Trim();
        }
        else if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..].Trim();
        }
        else if (trimmed.StartsWith('*'))
        {
            trimmed = trimmed.TrimStart('*').Trim();
        }

        if (!trimmed.StartsWith('+'))
        {
            return null;
        }

        if (isXmlDoc)
        {
            trimmed = UnescapeXml(trimmed);
        }

        var body = trimmed[1..].Trim();
        if (body.Length == 0 || !char.IsLetter(body[0]))
        {
            return null;
        }

        return ParseMarkerBody(body, trimmed, filePath, lineNumber);
    }

    // `&amp;` must be decoded last so that `&amp;lt;` yields the literal text `&lt;`.
    private static string UnescapeXml(string text) => text
        .Replace("&lt;", "<", StringComparison.Ordinal)
        .Replace("&gt;", ">", StringComparison.Ordinal)
        .Replace("&quot;", "\"", StringComparison.Ordinal)
        .Replace("&apos;", "'", StringComparison.Ordinal)
        .Replace("&amp;", "&", StringComparison.Ordinal);

    /// <summary>
    /// Parses all marker lines from a sequence of lines.
    /// </summary>
    public static List<ParsedMarker> ParseLines(IEnumerable<string> lines, string? filePath = null)
    {
        var markers = new List<ParsedMarker>();
        var lineNum = 0;
        foreach (var line in lines)
        {
            lineNum++;
            var parsed = ParseLine(line, filePath, lineNum);
            if (parsed is not null)
            {
                markers.Add(parsed);
            }
        }

        return markers;
    }

    /// <summary>
    /// Parses all marker comments in the given trivia. Pass trivia taken from the tree: copying it into a new
    /// <see cref="SyntaxTriviaList"/> would lose the source position.
    /// </summary>
    public static List<ParsedMarker> ParseTrivia(IEnumerable<SyntaxTrivia> triviaList)
    {
        var markers = new List<ParsedMarker>();
        foreach (var trivia in triviaList)
        {
            if (!IsCommentTrivia(trivia))
            {
                continue;
            }

            var lineSpan = trivia.GetLocation().GetLineSpan();
            var baseLine = lineSpan.StartLinePosition.Line + 1;
            var isXmlDoc = trivia.HasStructure;
            var lines = GetCommentLines(trivia);
            for (var i = 0; i < lines.Length; i++)
            {
                if (ParseLine(lines[i], lineSpan.Path, baseLine + i, isXmlDoc) is { } parsed)
                {
                    markers.Add(parsed with { TriviaSpanStart = trivia.SpanStart });
                }
            }
        }

        return markers;
    }

    private static bool IsCommentTrivia(SyntaxTrivia trivia) =>
        trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia
            or SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia;

    // Returns the comment's lines; block comment delimiters are removed while line numbering is preserved.
    private static string[] GetCommentLines(SyntaxTrivia trivia)
    {
        var text = trivia.ToFullString();
        if (trivia.Kind() is SyntaxKind.MultiLineCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia)
        {
            text = text.Trim();
            if (text.StartsWith("/*", StringComparison.Ordinal)) text = text[2..];
            if (text.EndsWith("*/", StringComparison.Ordinal)) text = text[..^2];
        }

        return text.ReplaceLineEndings("\n").Split('\n');
    }

    /// <summary>
    /// Parses every marker comment occurring anywhere in a <see cref="SyntaxTree"/>.
    /// Useful for file-level and free-standing markers like <c>+groupName</c>, <c>+kubebuilder:rbac</c>, etc.
    /// </summary>
    public static List<ParsedMarker> ParseSyntaxTreeComments(SyntaxTree tree)
    {
        var markers = new List<ParsedMarker>();
        var root = tree.GetRoot();
        foreach (var trivia in root.DescendantTrivia())
        {
            if (IsCommentTrivia(trivia))
            {
                markers.AddRange(ParseTrivia([trivia]));
            }
        }

        return markers;
    }

    /// <summary>
    /// Collects all marker comments across leading tokens of a declaration node up to and including
    /// its identifier (capturing comments before attributes, between attributes, and between attributes
    /// and modifiers/type/identifier).
    /// </summary>
    public static List<ParsedMarker> CollectLeadingCommentMarkers(SyntaxNode node, bool excludeDetachedFileGenerate = false)
    {
        var (startNode, stopToken) = ResolveHeaderTokenRange(node);
        var firstToken = startNode.GetFirstToken();
        if (firstToken == default)
        {
            return [];
        }

        var markers = new List<ParsedMarker>();
        var token = firstToken;
        var isFirst = true;

        while (token != default)
        {
            if (isFirst && excludeDetachedFileGenerate &&
                startNode is BaseTypeDeclarationSyntax { Parent: CompilationUnitSyntax or BaseNamespaceDeclarationSyntax })
            {
                // Detached comments above a blank line at file/namespace scope are package-level markers and must never leak onto the first type.
                var attached = GetAttachedLeadingTrivia(token.LeadingTrivia);
                markers.AddRange(ParseTrivia(attached));
            }
            else
            {
                markers.AddRange(ParseTrivia(token.LeadingTrivia));
            }

            isFirst = false;

            if (token == stopToken)
            {
                break;
            }

            // Also capture same-line trailing comments on preceding tokens (e.g. `[Attr] // +optional`)
            markers.AddRange(ParseTrivia(token.TrailingTrivia));

            var next = token.GetNextToken();
            if (next == default || next.SpanStart > stopToken.SpanStart)
            {
                break;
            }

            token = next;
        }

        return markers;
    }

    /// <summary>
    /// Returns leading trivia blocks that are separated by at least one blank line from the token's
    /// immediately attached comment/doc block.
    /// </summary>
    internal static IReadOnlyList<SyntaxTrivia> GetDetachedLeadingTrivia(SyntaxTriviaList triviaList)
    {
        var (detached, _) = SplitTriviaAtLastBlankLine(triviaList);
        return detached;
    }

    /// <summary>
    /// Returns the leading trivia block immediately attached to the token (after the last blank line).
    /// </summary>
    internal static IReadOnlyList<SyntaxTrivia> GetAttachedLeadingTrivia(SyntaxTriviaList triviaList)
    {
        var (_, attached) = SplitTriviaAtLastBlankLine(triviaList);
        return attached;
    }

    private static (IReadOnlyList<SyntaxTrivia> Detached, IReadOnlyList<SyntaxTrivia> Attached) SplitTriviaAtLastBlankLine(SyntaxTriviaList triviaList)
    {
        var blocks = new List<List<SyntaxTrivia>>();
        var current = new List<SyntaxTrivia>();
        var sawEolSinceContent = false;

        foreach (var trivia in triviaList)
        {
            if (trivia.IsKind(SyntaxKind.WhitespaceTrivia))
            {
                current.Add(trivia);
            }
            else if (trivia.IsKind(SyntaxKind.EndOfLineTrivia))
            {
                if (sawEolSinceContent)
                {
                    if (ContainsCommentTrivia(current))
                    {
                        blocks.Add(current);
                    }
                    current = [];
                }
                else
                {
                    sawEolSinceContent = true;
                    current.Add(trivia);
                }
            }
            else
            {
                sawEolSinceContent = false;
                current.Add(trivia);
            }
        }

        if (blocks.Count == 0)
        {
            return ([], [.. triviaList]);
        }

        var detachedList = new List<SyntaxTrivia>();
        foreach (var block in blocks)
        {
            detachedList.AddRange(block);
        }

        return (detachedList, current);
    }

    private static bool ContainsCommentTrivia(List<SyntaxTrivia> list) => list.Any(IsCommentTrivia);

    private static (SyntaxNode StartNode, SyntaxToken StopToken) ResolveHeaderTokenRange(SyntaxNode node)
    {
        if (node is VariableDeclaratorSyntax varDecl &&
            varDecl.Parent is VariableDeclarationSyntax declaration &&
            declaration.Parent is BaseFieldDeclarationSyntax fieldDecl)
        {
            return (fieldDecl, varDecl.Identifier);
        }

        return node switch
        {
            BaseTypeDeclarationSyntax typeDecl => (typeDecl, typeDecl.Identifier),
            PropertyDeclarationSyntax propDecl => (propDecl, propDecl.Identifier),
            MethodDeclarationSyntax methodDecl => (methodDecl, methodDecl.Identifier),
            ConstructorDeclarationSyntax ctorDecl => (ctorDecl, ctorDecl.Identifier),
            EnumMemberDeclarationSyntax enumMemberDecl => (enumMemberDecl, enumMemberDecl.Identifier),
            ParameterSyntax paramDecl => (paramDecl, paramDecl.Identifier),
            BaseFieldDeclarationSyntax baseFieldDecl => (baseFieldDecl, baseFieldDecl.Declaration.Variables.FirstOrDefault()?.Identifier ?? baseFieldDecl.GetFirstToken()),
            _ => (node, node.GetFirstToken())
        };
    }

    /// <summary>
    /// Extracts clean description text from a symbol's XML doc <c>&lt;summary&gt;</c>
    /// (or non-marker leading <c>//</c> comments if no XML summary exists).
    /// </summary>
    public static string? ExtractDescription(ISymbol symbol)
    {
        var xml = symbol.GetDocumentationCommentXml();
        if (!string.IsNullOrWhiteSpace(xml))
        {
            var summary = ExtractSummaryFromXml(xml);
            if (!string.IsNullOrWhiteSpace(summary))
            {
                return summary;
            }
        }

        // Fall back to reading leading trivia on declaring syntax nodes (across attributes up to identifier)
        foreach (var syntaxRef in symbol.DeclaringSyntaxReferences)
        {
            var node = syntaxRef.GetSyntax();
            var (startNode, stopToken) = ResolveHeaderTokenRange(node);
            var combinedTrivia = new List<SyntaxTrivia>();
            var token = startNode.GetFirstToken();
            var isFirst = true;
            while (token != default)
            {
                var leading = isFirst && startNode is BaseTypeDeclarationSyntax
                    ? GetAttachedLeadingTrivia(token.LeadingTrivia)
                    : token.LeadingTrivia;
                combinedTrivia.AddRange(leading);
                isFirst = false;

                if (token == stopToken)
                {
                    break;
                }

                var next = token.GetNextToken();
                if (next == default || next.SpanStart > stopToken.SpanStart)
                {
                    break;
                }
                token = next;
            }

            var desc = ExtractDescriptionFromTrivia(combinedTrivia);
            if (!string.IsNullOrWhiteSpace(desc))
            {
                return desc;
            }
        }

        return null;
    }

    private static string? ExtractSummaryFromXml(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            var summaryElem = doc.Descendants("summary").FirstOrDefault();
            if (summaryElem is null)
            {
                return null;
            }

            // References such as <see cref="T:My.Api.Widget"/> have no text of their own.
            foreach (var reference in summaryElem.Descendants().Where(e => e.IsEmpty).ToList())
            {
                var target = (string?)reference.Attribute("cref") ?? (string?)reference.Attribute("name") ??
                             (string?)reference.Attribute("langword") ?? (string?)reference.Attribute("href");
                if (target is not null)
                {
                    reference.ReplaceWith(new XText(reference.Attribute("cref") is null ? target : SimplifyCref(target)));
                }
            }

            var lines = summaryElem.Value
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith('+'))
                .ToList();

            return lines.Count == 0 ? null : string.Join("\n", lines);
        }
        catch
        {
            return null;
        }
    }

    // `T:My.Api.Widget`1` and `M:My.Api.Widget.Run(System.Int32)` read as `Widget` and `Run`.
    private static string SimplifyCref(string cref)
    {
        var name = cref.Split('(')[0];
        name = name[(name.LastIndexOfAny(['.', ':']) + 1)..];
        return name.Split('`', '{')[0];
    }

    private static string? ExtractDescriptionFromTrivia(IEnumerable<SyntaxTrivia> triviaList)
    {
        var xmlLines = new List<string>();
        var commentLines = new List<string>();

        foreach (var trivia in triviaList.Where(IsCommentTrivia))
        {
            // Plain block comments are usually license headers or commented-out code, never descriptions.
            if (trivia.IsKind(SyntaxKind.MultiLineCommentTrivia))
            {
                continue;
            }

            var target = trivia.HasStructure ? xmlLines : commentLines;
            foreach (var raw in GetCommentLines(trivia))
            {
                var line = raw.Trim().TrimStart('/', '*').Trim();
                if (line.Length > 0 && !line.StartsWith('+'))
                {
                    target.Add(line);
                }
            }
        }

        if (xmlLines.Count > 0)
        {
            var joinedXml = string.Join("\n", xmlLines);
            if (joinedXml.Contains("<summary>", StringComparison.Ordinal))
            {
                var summary = ExtractSummaryFromXml($"<member>{joinedXml}</member>");
                if (!string.IsNullOrWhiteSpace(summary))
                {
                    return summary;
                }
            }
        }

        return commentLines.Count > 0 ? string.Join("\n", commentLines) : null;
    }

    private static ParsedMarker ParseMarkerBody(string body, string rawText, string? filePath, int lineNumber)
    {
        // Upstream gengo / validation-gen strips trailing '#' inline comments on +k8s:* declarative validation markers.
        if (body.StartsWith("k8s:", StringComparison.OrdinalIgnoreCase))
        {
            var commentIdx = MarkerText.IndexOfTopLevel(body, '#');
            if (commentIdx >= 0)
            {
                body = body[..commentIdx].TrimEnd();
            }
        }

        ParsedMarker Positional(string name, string? value) =>
            new(name.Trim(), value?.Trim(), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), rawText, filePath, lineNumber);

        ParsedMarker Named(string name, string arguments)
        {
            var marker = Positional(name, null);
            try
            {
                return marker with { Arguments = ParseKeyValueArguments(marker, arguments) };
            }
            catch (FormatException ex)
            {
                throw marker.Error(ex.Message);
            }
        }

        // Named-argument markers (e.g. +kubebuilder:rbac:groups=apps,verbs=get)
        if (MarkerRegistry.FindNamedArgumentPrefix(body) is { } prefix)
        {
            return Named(prefix, body.Length == prefix.Length ? string.Empty : body[(prefix.Length + 1)..]);
        }

        // Marker names never contain '=', so the first one always delimits the value.
        // An assignment may be spelled `=` or `:=`; any later `:=` belongs to the value.
        var eqIdx = body.IndexOf('=');
        if (eqIdx < 0)
        {
            return Positional(body, null);
        }

        var isColonAssignment = eqIdx > 0 && body[eqIdx - 1] == ':';
        var name = body[..(isColonAssignment ? eqIdx - 1 : eqIdx)];
        var value = body[(eqIdx + 1)..];

        // Markers of other tools may use named arguments too (e.g. +foo:bar:a=1,b=2).
        var lastColon = name.LastIndexOf(':');
        if (!isColonAssignment && lastColon > 0 && MarkerRegistry.Find(name.Trim()) is null &&
            LooksLikeNamedArgumentList(body[(lastColon + 1)..]))
        {
            return Named(body[..lastColon], body[(lastColon + 1)..]);
        }

        return Positional(name, value);
    }

    private static Dictionary<string, string> ParseKeyValueArguments(ParsedMarker marker, string argsPart)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(argsPart))
        {
            return result;
        }

        var fields = MarkerRegistry.Find(marker.Name)?.Arguments;
        bool IsList(string key) => fields?.GetValueOrDefault(key) == MarkerValueKind.List;
        foreach (var rawPart in ParsedMarker.SplitArguments(argsPart, IsList))
        {
            var part = rawPart.Trim();
            if (part.Length == 0)
            {
                continue;
            }

            var eqIdx = part.IndexOf('=');
            if (eqIdx < 0)
            {
                throw marker.Error($"Expected '=' after marker argument '{part}'.");
            }

            var key = part[..eqIdx].Trim();
            var value = part[(eqIdx + 1)..].Trim();
            // Preserve list delimiters and the token kind of typed arguments.
            // A quoted "true" is a string and cannot satisfy a bool field.
            result[key] = fields?.GetValueOrDefault(key) switch
            {
                MarkerValueKind.String => ParsedMarker.ParseScalarString(value),
                MarkerValueKind.Bool or MarkerValueKind.Int or MarkerValueKind.List => value,
                _ => MarkerText.IsSingleQuotedLiteral(value) ? ParsedMarker.Unquote(value) : value
            };
        }

        return result;
    }

    private static bool LooksLikeNamedArgumentList(string argsPart)
    {
        var parts = MarkerText.SplitTopLevel(argsPart, ',');
        return parts.Count >= 2 && parts.All(part =>
        {
            var eq = part.IndexOf('=');
            return eq > 0 && IsValidArgumentIdentifier(part[..eq].Trim());
        });
    }

    private static bool IsValidArgumentIdentifier(string key)
    {
        if (key.Length == 0 || (!char.IsLetter(key[0]) && key[0] != '_'))
        {
            return false;
        }

        for (var i = 1; i < key.Length; i++)
        {
            var c = key[i];
            if (!char.IsLetterOrDigit(c) && c is not ('_' or '-'))
            {
                return false;
            }
        }

        return true;
    }
}
