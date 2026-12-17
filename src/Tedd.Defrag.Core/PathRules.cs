using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Tedd;

namespace Tedd.Defrag.Core;

public sealed class PathRules
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);
    private readonly CompiledRule[] _selected;
    private readonly CompiledRule[] _excluded;

    public PathRules(IEnumerable<PathRule> selected, IEnumerable<PathRule> excluded)
    {
        _selected = Compile(selected);
        _excluded = Compile(excluded);
    }

    public static string Normalize(string path)
    {
        if (path.Length == 0) return path;
        if (!path.Contains('/') && path[^1] != '\\') return path;
        return path.Replace('/', '\\').TrimEnd('\\');
    }
    public static void Validate(PathRule? rule)
    {
        ValidateShape(rule);
        try { _ = CompileRule(rule!); }
        catch (ArgumentException exception) { throw new ArgumentException("Invalid file rule.", exception); }
    }

    public bool HasExclusions => _excluded.Length > 0;
    public bool HasSelections => _selected.Length > 0;
    public bool IsExcluded(string path) => MatchesAny(_excluded, path, timeoutMatches: true);
    public bool IsSelected(string path) => _selected.Length == 0 || MatchesAny(_selected, path, timeoutMatches: false);

    public bool IsExcluded(ReadOnlySpan<char> path) => _excluded.Length > 0 && MatchesAnySpan(_excluded, path, timeoutMatches: true);
    public bool IsSelected(ReadOnlySpan<char> path) => _selected.Length == 0 || MatchesAnySpan(_selected, path, timeoutMatches: false);

    public bool IsExcluded(FileTable table, int fileIndex)
        => _excluded.Length > 0 && MatchesPathHandle(_excluded, table.Paths, table[fileIndex].Path, timeoutMatches: true);

    public bool IsSelected(FileTable table, int fileIndex)
        => _selected.Length == 0 || MatchesPathHandle(_selected, table.Paths, table[fileIndex].Path, timeoutMatches: false);

    public bool IsExcluded(PathTree paths, PathHandle path)
        => _excluded.Length > 0 && MatchesPathHandle(_excluded, paths, path, timeoutMatches: true);

    public bool IsSelected(PathTree paths, PathHandle path)
        => _selected.Length == 0 || MatchesPathHandle(_selected, paths, path, timeoutMatches: false);

    private static CompiledRule[] Compile(IEnumerable<PathRule> rules) => rules.Select(CompileRule).ToArray();

    private static CompiledRule CompileRule(PathRule rule)
    {
        ValidateShape(rule);
        return rule.Kind switch
        {
            PathRuleKind.Path => new(rule, Normalize(rule.Pattern), null, null),
            PathRuleKind.Wildcard => new(rule, null, new WildcardMatch(rule.Pattern.Replace('/', '\\'),
                WildcardOptions.Compiled | WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant, MatchTimeout), null),
            PathRuleKind.Glob => new(rule, null, null, new Regex(GlobExpression(rule.Pattern),
                RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout)),
            PathRuleKind.Regex => new(rule, null, null, new Regex(rule.Pattern,
                RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout)),
            _ => throw new ArgumentException("Unknown file-rule kind.")
        };
    }

    private static void ValidateShape(PathRule? rule)
    {
        if (rule is null || string.IsNullOrWhiteSpace(rule.Pattern) || rule.Pattern.Length > 32760 || rule.Pattern.Contains('\0') || !Enum.IsDefined(rule.Kind))
            throw new ArgumentException("Invalid file rule.");
    }

    private static bool MatchesAny(CompiledRule[] rules, string path, bool timeoutMatches)
    {
        if (rules.Length == 0) return false;
        string normalized = Normalize(path);
        foreach (var rule in rules)
        {
            try
            {
                bool match = rule.Source.Kind switch
                {
                    PathRuleKind.Path => normalized.Equals(rule.NormalizedPath, StringComparison.OrdinalIgnoreCase) ||
                        (normalized.Length > rule.NormalizedPath!.Length && normalized.StartsWith(rule.NormalizedPath, StringComparison.OrdinalIgnoreCase) && normalized[rule.NormalizedPath.Length] == '\\'),
                    PathRuleKind.Wildcard => rule.Wildcard!.IsMatch(normalized),
                    PathRuleKind.Glob => rule.Regex!.IsMatch(normalized),
                    PathRuleKind.Regex => rule.Regex!.IsMatch(path),
                    _ => false
                };
                if (match) return true;
            }
            // An exclusion must fail closed. A selected-file match fails open so it
            // cannot enlarge user scope after a pathological expression times out.
            catch (RegexMatchTimeoutException) when (timeoutMatches) { return true; }
        }
        return false;
    }

    private static bool MatchesPathHandle(CompiledRule[] rules, PathTree paths, PathHandle path, bool timeoutMatches)
    {
        Span<char> stackBuf = stackalloc char[512];
        if (paths.TryFormatPath(path, stackBuf, out int written))
            return MatchesAnySpan(rules, stackBuf.Slice(0, written), timeoutMatches);

        int required = paths.GetPathCharCount(path);
        char[] rented = ArrayPool<char>.Shared.Rent(required);
        try
        {
            if (!paths.TryFormatPath(path, rented, out written))
                return timeoutMatches;
            return MatchesAnySpan(rules, rented.AsSpan(0, written), timeoutMatches);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static bool MatchesAnySpan(CompiledRule[] rules, ReadOnlySpan<char> path, bool timeoutMatches)
    {
        if (rules.Length == 0) return false;
        ReadOnlySpan<char> normalized = path;
        char[]? rented = null;
        if (!path.IsEmpty && (path.Contains('/') || path[^1] == '\\'))
        {
            int trimmedLen = path.Length;
            while (trimmedLen > 0 && (path[trimmedLen - 1] == '\\' || path[trimmedLen - 1] == '/')) trimmedLen--;
            if (path.Slice(0, trimmedLen).Contains('/'))
            {
                rented = ArrayPool<char>.Shared.Rent(trimmedLen);
                Span<char> dst = rented.AsSpan(0, trimmedLen);
                for (int i = 0; i < trimmedLen; i++) dst[i] = path[i] == '/' ? '\\' : path[i];
                normalized = dst;
            }
            else
            {
                normalized = path.Slice(0, trimmedLen);
            }
        }

        string? normalizedString = null;
        try
        {
            foreach (var rule in rules)
            {
                try
                {
                    bool match = rule.Source.Kind switch
                    {
                        PathRuleKind.Path => normalized.Equals(rule.NormalizedPath.AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                            (normalized.Length > rule.NormalizedPath!.Length &&
                             normalized.StartsWith(rule.NormalizedPath.AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                             normalized[rule.NormalizedPath.Length] == '\\'),
                        PathRuleKind.Wildcard => rule.Wildcard!.IsMatch(normalizedString ??= normalized.ToString()),
                        PathRuleKind.Glob => rule.Regex!.IsMatch(normalized),
                        PathRuleKind.Regex => rule.Regex!.IsMatch(path),
                        _ => false
                    };
                    if (match) return true;
                }
                catch (RegexMatchTimeoutException) when (timeoutMatches) { return true; }
            }
            return false;
        }
        finally
        {
            if (rented != null) ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static string GlobExpression(string pattern)
    {
        string value = pattern.Replace('/', '\\');
        var expression = new StringBuilder("\\A");
        for (int i = 0; i < value.Length; i++)
        {
            char current = value[i];
            if (current == '*' && i + 1 < value.Length && value[i + 1] == '*')
            {
                i++;
                if (i + 1 < value.Length && value[i + 1] == '\\')
                {
                    i++;
                    expression.Append("(?:.*\\\\)?");
                }
                else expression.Append(".*");
            }
            else if (current == '*') expression.Append("[^\\\\]*");
            else if (current == '?') expression.Append("[^\\\\]");
            else expression.Append(Regex.Escape(current.ToString()));
        }
        return expression.Append("\\z").ToString();
    }

    private sealed record CompiledRule(PathRule Source, string? NormalizedPath, WildcardMatch? Wildcard, Regex? Regex);
}
