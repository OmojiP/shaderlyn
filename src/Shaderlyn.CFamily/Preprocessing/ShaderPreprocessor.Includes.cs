using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>取り込み先の解決、循環の検出、展開結果の使い回し。</summary>
internal sealed partial class ShaderPreprocessor
{
    /// <summary><c>#pragma once</c> を書いたファイルの目印のマクロ名に付ける。識別子には書けない形にする。</summary>
    private const string OnceMarkerPrefix = "#pragma once:";

    private readonly HashSet<string> _activeFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IncludeTracker> _trackers = [];

    /// <summary>展開中の取り込みが参照・変更したマクロ。</summary>
    private sealed class IncludeTracker
    {
        public Dictionary<string, ulong> Reads { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Writes { get; } = new(StringComparer.Ordinal);

        /// <summary>結果が、マクロ以外の状態にもよるか。</summary>
        public bool IsUncacheable { get; set; }
    }

    private void StartTracking()
    {
        if (_options.IncludeCache is null)
        {
            return;
        }

        _table.OnRead = name =>
        {
            foreach (IncludeTracker tracker in _trackers)
            {
                if (!tracker.Writes.Contains(name) && !tracker.Reads.ContainsKey(name))
                {
                    tracker.Reads.Add(name, Fingerprint(name));
                }
            }
        };

        _table.OnWrite = (name, when) =>
        {
            foreach (IncludeTracker tracker in _trackers)
            {
                // 一部の構成だけの書き換えでは、前の定義も結果に残る。
                if (when.Kind != PresenceKind.Always && !tracker.Writes.Contains(name) && !tracker.Reads.ContainsKey(name))
                {
                    tracker.Reads.Add(name, Fingerprint(name));
                }

                tracker.Writes.Add(name);
            }
        };
    }

    private ulong Fingerprint(string name)
    {
        ulong hash = 14695981039346656037;

        foreach (MacroChoice choice in _table.HistoryOf(name).IsDefault ? [] : _table.HistoryOf(name))
        {
            hash = (hash ^ choice.When.ContentHash) * 1099511628211;
            hash = (hash ^ (choice.Definition?.ContentHash ?? 0)) * 1099511628211;
        }

        return hash;
    }

    private static ShaderSyntaxToken? ExtraIncludeToken(ImmutableArray<ShaderSyntaxToken> line)
        => line is [{ Kind: ShaderSyntaxKind.StringLiteralToken }, { } extra, ..] ? extra : null;

    private void ProcessInclude(ShaderSyntaxToken directive, ImmutableArray<ShaderSyntaxToken> line, NodeBuilder output)
    {
        if (ExtractIncludePath(line) is not { } path)
        {
            ReportError(directive, "#include のパスを解釈できません。");
            return;
        }

        if ((_options.UnityRules || _options.Language?.UsesFxcDirectiveRules == true) && ExtraIncludeToken(line) is { } extra)
        {
            ReportError(extra, $"#{directive.Text} のパスの後には何も書けません: '{extra.Text}'。");
        }

        IncludeReference reference = new(path, GetIncludePathLocation(directive, line), ResolvedFilePath: null) { Directive = directive.Text };

        if (_options.IncludeResolver is not { } resolver)
        {
            _records.UnresolvedIncludes.Add(path);
            _records.Includes.Add(reference);
            return;
        }

        string includingFile = directive.Source.FilePath;

        if (!TryResolveInclude(resolver, path, includingFile, out SourceText? included, out bool fromFallback))
        {
            _records.UnresolvedIncludes.Add(path);
            _records.Includes.Add(reference with { OutsideBoundaryPath = resolver.FindOutsideBoundary(path, includingFile) });

            if (_options.ReportUnresolvedIncludes)
            {
                Report(ShaderDescriptors.UnresolvedInclude, directive.GetLocation(), path, string.Empty);
            }

            return;
        }

        _records.Includes.Add(reference with { ResolvedFilePath = included.FilePath, IsUtf16 = included.IsUtf16, IsResolvedFromFallback = fromFallback });

        // #pragma once を書いたファイルは、まだ取り込んでいない構成でだけ取り込む。
        // 別の構成で先に取り込んでいても、その中身は別のマクロで展開したものなので、条件を広げて使い回さない。
        Presence first = _table.WhenDefined(OnceMarkerPrefix + included.FilePath, _path).Not();
        Presence at = _space.And(_path, first);

        if (at.Kind == PresenceKind.Never)
        {
            _records.ResolvedIncludes.Add(included.FilePath);
            return;
        }

        if (_activeFiles.Contains(included.FilePath))
        {
            Report(ShaderDescriptors.CircularInclude, directive.GetLocation(), path);

            // 循環かどうかは、そのときの取り込みの連なりで決まる。囲んでいる取り込みの結果は使い回せない。
            MarkUncacheable();
            return;
        }

        if (_activeFiles.Count >= _options.MaxIncludeDepth)
        {
            ReportError(directive, $"include の入れ子が深すぎます (上限 {_options.MaxIncludeDepth} 段)。");
            return;
        }

        _records.ResolvedIncludes.Add(included.FilePath);

        Presence outer = _path;
        NodeBuilder body = new();
        _path = at;
        _activeFiles.Add(included.FilePath);
        ExpandFile(included, body);
        _activeFiles.Remove(included.FilePath);
        _path = outer;
        AddChoice(output, [new ChoiceBranch(first, body.ToSequence())]);
    }

    /// <summary>取り込んだファイルを展開する。参照するマクロの定義が同じ展開結果があれば使い回す。</summary>
    /// <remarks>
    /// 使い回すのは、条件の外で取り込んだ場合だけである。条件の中では、囲む条件によって通らない分岐が変わる。
    /// 利用者のヘッダは、編集した内容がすぐ反映されるように覚えない。
    /// </remarks>
    private void ExpandFile(SourceText included, NodeBuilder output)
    {
        if (_options.IncludeCache is not { } cache || _path.Kind != PresenceKind.Always || IsUserFile(included.FilePath))
        {
            if (IsUserFile(included.FilePath))
            {
                MarkUncacheable();
            }

            ProcessFile(included, output);
            return;
        }

        int optionsHash = _fingerprint ??= _options.FingerprintForCache;

        if (cache.Find(included.FilePath, optionsHash, reads => reads.All(read => Fingerprint(read.Key) == read.Value)) is { } known)
        {
            Replay(known, output);
            return;
        }

        IncludeTracker tracker = new();
        PreprocessRecords.Mark mark = _records.CreateMark();
        NodeBuilder body = new();
        _trackers.Add(tracker);
        ProcessFile(included, body);
        _trackers.Remove(tracker);

        NodeSequence nodes = body.ToSequence();
        output.Add(nodes);

        if (!tracker.IsUncacheable)
        {
            cache.Add(included.FilePath, optionsHash, new CachedInclude(
                nodes,
                [.. tracker.Writes.Select(name => new KeyValuePair<string, ImmutableArray<MacroChoice>>(name, _table.HistoryOf(name)))],
                [.. tracker.Reads],
                _records.Since(mark)));
        }
    }

    private int? _fingerprint;

    private void Replay(CachedInclude known, NodeBuilder output)
    {
        foreach ((string name, ulong fingerprint) in known.Reads)
        {
            foreach (IncludeTracker tracker in _trackers)
            {
                if (!tracker.Writes.Contains(name))
                {
                    tracker.Reads.TryAdd(name, fingerprint);
                }
            }
        }

        foreach ((string name, ImmutableArray<MacroChoice> history) in known.Macros)
        {
            _table.Restore(name, history);
        }

        _records.Append(known.Records);
        output.Add(known.Nodes);
    }

    private void MarkUncacheable()
    {
        foreach (IncludeTracker tracker in _trackers)
        {
            tracker.IsUncacheable = true;
        }
    }

    /// <summary>取り込み先を解決する。書いたファイルから解決できなければ、<see cref="PreprocessorOptions.FallbackIncludingFilePath"/> から解決する。</summary>
    private bool TryResolveInclude(
        IIncludeResolver resolver,
        string path,
        string includingFile,
        [NotNullWhen(true)] out SourceText? included,
        out bool fromFallback)
    {
        fromFallback = false;

        if (resolver.TryResolve(path, includingFile, out included))
        {
            return true;
        }

        if (_options.FallbackIncludingFilePath is not { } fallback
            || string.Equals(Path.GetDirectoryName(fallback), Path.GetDirectoryName(includingFile), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 結果が、解析しているファイルの場所によって変わる。
        MarkUncacheable();
        fromFallback = resolver.TryResolve(path, fallback, out included);
        return fromFallback;
    }

    /// <summary>パスの位置を返す。<c>&lt;...&gt;</c> は字句解析で分かれているので、<c>&lt;</c> から <c>&gt;</c> までを 1 つの範囲にする。</summary>
    private static Location GetIncludePathLocation(ShaderSyntaxToken directive, ImmutableArray<ShaderSyntaxToken> line)
    {
        if (line.IsEmpty)
        {
            return directive.GetLocation();
        }

        ShaderSyntaxToken first = line[0];

        return first.Kind != ShaderSyntaxKind.StringLiteralToken
               && line.LastOrDefault(t => t.Kind == ShaderSyntaxKind.GreaterThanToken) is { } last
               && last.Span.End > first.Span.Start
            ? Location.Create(first.Source, TextSpan.FromBounds(first.Span.Start, last.Span.End))
            : first.GetLocation();
    }

    private static string? ExtractIncludePath(ImmutableArray<ShaderSyntaxToken> line)
    {
        if (line is [{ Kind: ShaderSyntaxKind.StringLiteralToken } literal, ..])
        {
            return literal.ValueText;
        }

        if (line is not [{ Kind: ShaderSyntaxKind.LessThanToken }, ..] || !line.Any(t => t.Kind == ShaderSyntaxKind.GreaterThanToken))
        {
            return null;
        }

        string path = string.Concat(line.Skip(1).TakeWhile(t => t.Kind != ShaderSyntaxKind.GreaterThanToken).Select(t => t.Text));
        return path.Length > 0 ? path : null;
    }

    /// <summary><c>#pragma</c> を、解析しているファイルへ伝わるものと伝わらないものに分ける (<see cref="PreprocessorOptions.PragmaIncludeDirectives"/>)。</summary>
    /// <remarks>展開結果を使い回しても同じになるよう、展開中ではなく、最後に取り込みのつながりをたどって決める。</remarks>
    private (ImmutableArray<PragmaDirective> Pragmas, ImmutableArray<PragmaDirective> Ignored) PartitionPragmas()
    {
        if (_options.PragmaIncludeDirectives is not { } propagating || _records.Includes.Count == 0)
        {
            return ([.. _records.Pragmas], []);
        }

        ILookup<string, IncludeReference> targets = _records.Includes
            .Where(i => i.ResolvedFilePath is not null && i.Location.FilePath is not null)
            .ToLookup(i => i.Location.FilePath!, StringComparer.OrdinalIgnoreCase);
        HashSet<string> included = new(targets.SelectMany(g => g).Select(i => i.ResolvedFilePath!), StringComparer.OrdinalIgnoreCase);

        // どこにも取り込まれていないファイルを起点に、伝える指令だけでたどる。
        HashSet<string> reached = new(targets.Select(g => g.Key).Where(file => !included.Contains(file)), StringComparer.OrdinalIgnoreCase);
        Queue<string> pending = new(reached);

        while (pending.TryDequeue(out string? file))
        {
            foreach (IncludeReference include in targets[file])
            {
                if (propagating.Contains(include.Directive) && reached.Add(include.ResolvedFilePath!))
                {
                    pending.Enqueue(include.ResolvedFilePath!);
                }
            }
        }

        ILookup<bool, PragmaDirective> pragmas = _records.Pragmas.ToLookup(
            p => p.NameToken.Source.FilePath is not { } file || !included.Contains(file) || reached.Contains(file));

        return ([.. pragmas[true]], [.. pragmas[false]]);
    }
}
