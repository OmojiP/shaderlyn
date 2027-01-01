using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

internal sealed partial class SlangConformanceAnalyzer
{
    /// <summary>ジェネリックの宣言の有効範囲と、型引数・呼び出す関数の解決。</summary>
    private sealed class GenericIndex
    {
        /// <summary>値を特定できない型引数。</summary>
        private const string Unknown = "?";

        private readonly ImmutableArray<ShaderSyntaxToken> _tokens;
        private readonly ExpressionTypeBinder _binder;
        private readonly Dictionary<(string, string), string> _members;
        private readonly Dictionary<string, HashSet<string>?> _interfaces;
        private readonly Dictionary<ShaderSyntaxToken, int> _positions = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, (int Start, int End)?> _aliases = new(StringComparer.Ordinal);
        private readonly List<(int Start, int End, Generic Generic)> _scopes = [];
        private readonly HashSet<string> _namespaces;
        private readonly Dictionary<FunctionDeclarationSyntax, Generic> _functions = [];
        private readonly ILookup<string, FunctionDeclarationSyntax> _named;

        /// <param name="tokens">解析するファイルと取り込んだモジュールのトークン。</param>
        /// <param name="root">構文木。</param>
        /// <param name="binder">式の型を求める binder。</param>
        /// <param name="members">型の中の関連型。</param>
        /// <param name="interfaces">インターフェイスの継承元。</param>
        public GenericIndex(ImmutableArray<ShaderSyntaxToken> tokens, CompilationUnitSyntax root, ExpressionTypeBinder binder,
            Dictionary<(string, string), string> members, Dictionary<string, HashSet<string>?> interfaces)
        {
            _tokens = tokens;
            _binder = binder;
            _members = members;
            _interfaces = interfaces;

            for (int i = 0; i < tokens.Length; i++)
            {
                _positions.TryAdd(tokens[i], i);
            }

            _namespaces = [.. tokens.Where((t, i) => i > 0 && tokens[i - 1].Text == "namespace" && t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text)];
            CollectAliases();
            CollectTypeScopes();
            FunctionDeclarationSyntax[] functions = [.. root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()];

            foreach (FunctionDeclarationSyntax function in functions.Where(f => !f.GenericParameterTokens.IsDefaultOrEmpty))
            {
                if (Read(function) is { } generic)
                {
                    _functions[function] = generic;

                    if (function.FirstToken is { } first && function.LastToken is { } last && _positions.TryGetValue(first, out int start) && _positions.TryGetValue(last, out int end))
                    {
                        _scopes.Add((Math.Min(start, _positions.GetValueOrDefault(function.GenericParameterTokens[0], start)), end, generic));
                    }
                }
            }

            _named = functions.ToLookup(f => f.Name, StringComparer.Ordinal);
        }

        /// <summary>ジェネリックの関数かメソッドが存在するか。</summary>
        public bool HasFunctions => _functions.Count > 0;

        /// <summary>名前だけで呼び出せるジェネリックの関数。同じ名前の関数が 2 つ以上存在する場合は <see langword="null"/>。</summary>
        public Dictionary<string, Generic?> GlobalFunctions()
        {
            Dictionary<string, Generic?> result = new(StringComparer.Ordinal);

            foreach (FunctionDeclarationSyntax function in _functions.Keys.Where(f => f.Parent is not StructDeclarationSyntax))
            {
                result[function.Name] = _named[function.Name].Count(f => f.Parent is not StructDeclarationSyntax) == 1 ? _functions[function] : null;
            }

            return result;
        }

        /// <summary>位置 <paramref name="at"/> で参照できる型の仮引数 <paramref name="name"/> の宣言。内側の宣言を優先する。</summary>
        public Generic? ScopeOf(ShaderSyntaxToken at, string name)
        {
            if (!_positions.TryGetValue(at, out int position))
            {
                return null;
            }

            Generic? found = null;
            int length = int.MaxValue;

            foreach ((int start, int end, Generic generic) in _scopes)
            {
                if (start <= position && position <= end && end - start < length && generic.Parameters.Contains(name))
                {
                    found = generic;
                    length = end - start;
                }
            }

            return found;
        }

        /// <summary>メソッドと名前空間の関数の呼び出しが指す、ジェネリックの関数。1 つに特定できない場合は <see langword="null"/>。</summary>
        public Generic? MemberCallee(InvocationExpressionSyntax call)
        {
            string? name;
            Func<FunctionDeclarationSyntax, bool> belongs;

            switch (call.Target)
            {
                case IdentifierExpressionSyntax or GenericNameExpressionSyntax:
                    name = SlangExecutedCode.CalleeName(call);

                    if (call.FirstAncestorOrDefault<StructDeclarationSyntax>() is not { } owner)
                    {
                        return null;
                    }

                    belongs = f => f.Parent == owner;
                    break;

                case MemberAccessExpressionSyntax access:
                    name = access.Name;

                    if (access.Target is IdentifierExpressionSyntax { Name: "this" })
                    {
                        StructDeclarationSyntax? self = call.FirstAncestorOrDefault<StructDeclarationSyntax>();
                        belongs = f => self is not null && f.Parent == self;
                        break;
                    }

                    // R.g()・N::g() は型と名前空間の名前、それ以外は値の型。
                    string? type = access.Target is IdentifierExpressionSyntax identifier && _binder.ResolveName(identifier).Candidates.IsDefaultOrEmpty
                        ? identifier.Name
                        : _binder.GetEvaluatorFor(access.Target).Evaluate(access.Target)?.Split('<')[0];

                    if (type is null)
                    {
                        return null;
                    }

                    HashSet<string> owners = call.Target.FirstToken is { } at && ScopeOf(at, type) is { } scope
                        ? BasesOf(scope.Constraints[scope.Parameters.IndexOf(type)])
                        : [type];
                    belongs = f => f.Parent switch
                    {
                        StructDeclarationSyntax structure => owners.Contains(structure.Name) || (structure.Keyword.Text != "interface" && Inherits(type, structure.Name)),
                        NamespaceDeclarationSyntax space => space.Name == type,
                        _ => false,
                    };
                    break;

                default:
                    return null;
            }

            return name is not null && _named[name].Where(belongs).Take(2).ToArray() is [var only] ? _functions.GetValueOrDefault(only) : null;

            // 基底の構造体のメソッド。
            bool Inherits(string derived, string ancestor)
            {
                for (int depth = 0; depth < 16 && _binder.Program.Structs.FirstOrDefault(s => s.Name == derived)?.BaseTypeName is { } next; depth++)
                {
                    if (next == ancestor)
                    {
                        return true;
                    }

                    derived = next;
                }

                return false;
            }
        }

        private HashSet<string> BasesOf(IEnumerable<string> names)
        {
            HashSet<string> set = new(StringComparer.Ordinal);
            Queue<string> pending = new(names);

            while (pending.TryDequeue(out string? name))
            {
                if (set.Add(name))
                {
                    foreach (string b in _interfaces.GetValueOrDefault(name) ?? [])
                    {
                        pending.Enqueue(b);
                    }
                }
            }

            return set;
        }

        /// <summary>
        /// 型引数の並びを、型ごとの文字列 (<c>S</c>・<c>Box&lt;int&gt;</c>・<c>U.Element</c>) にする。別名と関連型は、指す型に置き換える。特定できない型引数は <see langword="null"/>。
        /// </summary>
        public List<string?> Arguments(ImmutableArray<ShaderSyntaxToken> tokens)
            => [.. Split(tokens).Select(a => Resolve(a, 0) is var type && type == Unknown ? null : type)];

        /// <summary>型の名前を、別名が指す型に置き換える。</summary>
        public string? ResolveName(string name)
            => _aliases.GetValueOrDefault(name) is { } alias && Resolve(_tokens[alias.Start..alias.End], 1) is var type && type != Unknown ? type : _aliases.ContainsKey(name) ? null : name;

        /// <summary>型 <paramref name="type"/> の関連型。</summary>
        public string? Member(string type, string member)
            => _members.GetValueOrDefault((type.Split('<')[0], member)) is { } found
                // 型の中で宣言した構造体の名前は、インターフェイスの関連型と同じになる。
                ? found == member ? found : ResolveName(found)
                : null;

        /// <summary>文字列 <c>Box&lt;int, S&gt;</c> を、型の名前と型引数に分ける。</summary>
        public static (string Name, List<string> Arguments) Parse(string type)
        {
            int open = type.IndexOf('<');

            if (open < 0)
            {
                return (type, []);
            }

            List<string> arguments = [];
            int depth = 0;
            int start = open + 1;

            for (int i = open; i < type.Length; i++)
            {
                depth += type[i] switch { '<' => 1, '>' => -1, _ => 0 };

                if ((type[i] == ',' && depth == 1) || (type[i] == '>' && depth == 0))
                {
                    arguments.Add(type[start..i].Trim());
                    start = i + 1;
                }
            }

            return (type[..open], arguments);
        }

        private static List<ImmutableArray<ShaderSyntaxToken>> Split(ImmutableArray<ShaderSyntaxToken> tokens)
        {
            List<ImmutableArray<ShaderSyntaxToken>> parts = [];
            int depth = 0;
            int start = 0;

            for (int i = 0; i < tokens.Length; i++)
            {
                depth += tokens[i].Kind switch
                {
                    ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBracketToken => 1,
                    ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CloseBracketToken => -1,
                    ShaderSyntaxKind.GreaterThanGreaterThanToken => -2,
                    _ => 0,
                };

                if (tokens[i].Kind == ShaderSyntaxKind.CommaToken && depth == 0)
                {
                    parts.Add(tokens[start..i]);
                    start = i + 1;
                }
            }

            parts.Add(tokens[start..]);
            return parts;
        }

        private string Resolve(ImmutableArray<ShaderSyntaxToken> type, int depth)
        {
            if (type.IsDefaultOrEmpty || depth > 16)
            {
                return Unknown;
            }

            if (type is [{ Kind: ShaderSyntaxKind.NumericLiteralToken } number])
            {
                return number.Text;
            }

            if (type[0].Kind != ShaderSyntaxKind.IdentifierToken || type[0].Text is "expand" or "each" or "functype" or "const" or "struct" or "no_diff")
            {
                return Unknown;
            }

            // N.S と N::S は、名前空間を除いた名前にする。
            if (type.Length > 2 && type[1].Kind is ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken && _namespaces.Contains(type[0].Text))
            {
                return Resolve(type[2..], depth + 1);
            }

            string name = type[0].Text;
            int next = 1;
            string result;

            if (next < type.Length && type[next].Kind == ShaderSyntaxKind.LessThanToken)
            {
                // 呼び出しの型引数の最後の > は、>> で閉じると並びに入らない (f<Box<T>>(x))。
                int angle = 0;
                int close = next;

                for (; close < type.Length; close++)
                {
                    angle += type[close].Kind switch { ShaderSyntaxKind.LessThanToken => 1, ShaderSyntaxKind.GreaterThanToken => -1, ShaderSyntaxKind.GreaterThanGreaterThanToken => -2, _ => 0 };

                    if (angle <= 0)
                    {
                        break;
                    }
                }

                if (_aliases.ContainsKey(name))
                {
                    return Unknown;
                }

                ImmutableArray<ShaderSyntaxToken> inner = type[(next + 1)..close];

                // Outer<Inner<int>> を閉じる >> は、内側の並びでは 1 つの > にあたる。
                List<string> arguments = [.. Split(inner).Select(a => Resolve(a, depth + 1))];
                result = $"{name}<{string.Join(",", arguments)}>";
                result = (name, arguments) switch
                {
                    ("vector", [var element, var size]) when SlangConformanceModel.IsNumeric(element) && size is "1" or "2" or "3" or "4" => element + size,
                    ("matrix", [var element, var rows, var columns, ..]) when SlangConformanceModel.IsNumeric(element) && rows is "1" or "2" or "3" or "4" && columns is "1" or "2" or "3" or "4" => $"{element}{rows}x{columns}",
                    _ => result,
                };
                next = close + 1;
            }
            else if (_aliases.TryGetValue(name, out (int Start, int End)? alias) && ScopeOf(type[0], name) is null)
            {
                result = alias is { } target ? Resolve(_tokens[target.Start..target.End], depth + 1) : Unknown;

                if (result == Unknown)
                {
                    return Unknown;
                }
            }
            else
            {
                result = name;
            }

            while (next < type.Length)
            {
                switch (type[next].Kind)
                {
                    case ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken when next + 1 < type.Length && type[next + 1].Kind == ShaderSyntaxKind.IdentifierToken:
                        if (ScopeOf(type[0], name) is not null)
                        {
                            // U.Element は、U の制約から判定する。
                            result += "." + type[next + 1].Text;
                        }
                        else if (Member(result, type[next + 1].Text) is { } member)
                        {
                            result = member;
                        }
                        else
                        {
                            return Unknown;
                        }

                        next += 2;
                        break;

                    case ShaderSyntaxKind.AsteriskToken:
                        result = $"Ptr<{result}>";
                        next++;
                        break;

                    case ShaderSyntaxKind.OpenBracketToken:
                        int bracket = type.ToList().FindIndex(next, t => t.Kind == ShaderSyntaxKind.CloseBracketToken);

                        if (bracket < 0)
                        {
                            return Unknown;
                        }

                        result = $"Array<{result},{(bracket == next + 2 ? type[next + 1].Text : Unknown)}>";
                        next = bracket + 1;
                        break;

                    default:
                        return Unknown;
                }
            }

            return result;
        }

        /// <summary>1 度だけ宣言した別名。同じ名前の宣言が 2 つ以上存在する場合は、指す型を null にする。</summary>
        private void CollectAliases()
        {
            for (int i = 0; i + 2 < _tokens.Length; i++)
            {
                if (_tokens[i].Text is "typealias" or "associatedtype" && _tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken)
                {
                    int end = EndOf(i);
                    Add(_tokens[i + 1].Text, _tokens[i].Text == "typealias" && _tokens[i + 2].Kind == ShaderSyntaxKind.EqualsToken ? (i + 3, end) : null);
                }
                else if (_tokens[i].Text == "typedef")
                {
                    int end = EndOf(i);

                    if (end > i + 2 && _tokens[end - 1].Kind == ShaderSyntaxKind.IdentifierToken)
                    {
                        Add(_tokens[end - 1].Text, (i + 1, end - 1));
                    }
                }
            }

            int EndOf(int start)
            {
                int end = start;

                while (end < _tokens.Length && _tokens[end].Kind != ShaderSyntaxKind.SemicolonToken)
                {
                    end++;
                }

                return end;
            }

            void Add(string name, (int, int)? target) => _aliases[name] = _aliases.ContainsKey(name) ? null : target;
        }

        /// <summary>ジェネリックの構造体・インターフェイス・extension の有効範囲。</summary>
        private void CollectTypeScopes()
        {
            for (int i = 0; i + 1 < _tokens.Length; i++)
            {
                if (_tokens[i].Text is not ("struct" or "class" or "interface" or "extension" or "__extension"))
                {
                    continue;
                }

                int start = i;
                int open = _tokens[i + 1].Kind == ShaderSyntaxKind.LessThanToken ? i + 1
                    : _tokens[i].Text is not ("extension" or "__extension") && i + 2 < _tokens.Length && _tokens[i + 2].Kind == ShaderSyntaxKind.LessThanToken ? i + 2
                    : -1;

                if (open < 0 && i > 1 && _tokens[i - 1].Kind == ShaderSyntaxKind.GreaterThanToken && GenericBefore(_tokens, i - 1) is { } before)
                {
                    open = before;
                    start = before;
                }

                if (open < 0)
                {
                    continue;
                }

                (List<string> parameters, List<List<string>> constraints, int next) = ReadGenericParameters(_tokens, open);
                next = Math.Max(next, i);
                int brace = next;

                while (brace < _tokens.Length && _tokens[brace].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken))
                {
                    brace++;
                }

                if (parameters.Count == 0 || brace >= _tokens.Length || _tokens[brace].Kind != ShaderSyntaxKind.OpenBraceToken)
                {
                    continue;
                }

                ReadWhere(_tokens, next, parameters, constraints);
                int depth = 0;
                int end = brace;

                for (; end < _tokens.Length; end++)
                {
                    depth += _tokens[end].Kind switch { ShaderSyntaxKind.OpenBraceToken => 1, ShaderSyntaxKind.CloseBraceToken => -1, _ => 0 };

                    if (depth == 0)
                    {
                        break;
                    }
                }

                _scopes.Add((start, end, new Generic(_tokens[i + 1].Text, [.. parameters], [.. constraints.Select(c => c.ToImmutableArray())])
                {
                    Associated = ReadAssociated(_tokens, next, parameters),
                    Special = ReadSpecial(_tokens, next, parameters),
                }));
            }
        }

        /// <summary>関数の宣言の型の仮引数と制約。</summary>
        private Generic? Read(FunctionDeclarationSyntax function)
        {
            Dictionary<string, ImmutableArray<ShaderSyntaxToken>> defaults = [];
            (List<string> parameters, List<List<string>> constraints, _) = ReadGenericParameters(function.GenericParameterTokens, 0, defaults);

            if (parameters.Count == 0 || !_positions.TryGetValue(function.OpenParen, out int close) || !_positions.TryGetValue(function.CloseParen, out int end))
            {
                return null;
            }

            ReadWhere(_tokens, end + 1, parameters, constraints);

            // 仮引数の並び (型と配列の大きさ) に出てくる型の仮引数は、実引数から決まりうる。
            HashSet<string> mentioned = [.. _tokens.Skip(close + 1).Take(end - close - 1).Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text)];

            // ほかの型の仮引数の制約の型引数 (TArray : IArray<T> の T) と where の制約に出てくる仮引数も、その型の仮引数から決まりうる。
            int angle = 0;

            foreach (ShaderSyntaxToken token in function.GenericParameterTokens)
            {
                angle += token.Kind switch { ShaderSyntaxKind.LessThanToken => 1, ShaderSyntaxKind.GreaterThanToken => -1, ShaderSyntaxKind.GreaterThanGreaterThanToken => -2, _ => 0 };

                if (angle >= 2 && token.Kind == ShaderSyntaxKind.IdentifierToken)
                {
                    mentioned.Add(token.Text);
                }
            }

            for (int k = end + 1; k < _tokens.Length && _tokens[k].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken); k++)
            {
                // where countof(TIndex) == N の N は、並びの数から決まらない (slangc は特殊化できない。E39999)。
                bool countedValue = _tokens[k - 1].Kind == ShaderSyntaxKind.EqualsEqualsToken && _tokens[k - 2].Kind == ShaderSyntaxKind.CloseParenToken
                                    && Enumerable.Range(1, Math.Min(k - 2, 8)).Select(back => _tokens[k - 2 - back]).TakeWhile(t => t.Kind != ShaderSyntaxKind.EqualsEqualsToken)
                                        .Any(t => t.Text == "countof");

                if (_tokens[k].Kind == ShaderSyntaxKind.IdentifierToken && _tokens[k - 1].Text != "where" && !countedValue)
                {
                    mentioned.Add(_tokens[k].Text);
                }
            }

            return new Generic(function.Name, [.. parameters], [.. constraints.Select(c => c.ToImmutableArray())])
            {
                Declaration = function,
                Defaults = defaults.ToImmutableDictionary(),
                Associated = ReadAssociated(_tokens, end + 1, parameters),
                Mentioned = [.. parameters.Select(mentioned.Contains)],
                Special = ReadSpecial(_tokens, end + 1, parameters),
            };
        }
    }
}
