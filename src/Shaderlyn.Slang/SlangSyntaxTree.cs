using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Slang.Parsing;

namespace Shaderlyn.Slang;

// Slang のコードを解析して、構文木 (ShaderSyntaxTree) を作る入口。
internal static class SlangSyntaxTree
{
    // Slang のコードを解析して構文木を作る。
    // text は解析対象のソーステキスト。
    // options はプリプロセッサの設定。
    // isStandardModule はslangc に入っている標準のモジュールか (名前の区切りは /)。そのモジュールのファイルは探さない。
    public static ShaderSyntaxTree Parse(SourceText text, PreprocessorOptions? options = null, Func<string, bool>? isStandardModule = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        PreprocessorOptions effective = options ?? new PreprocessorOptions();

        if (effective.Language is not SlangLanguageOptions)
        {
            effective = effective with { Language = SlangLanguageOptions.Default };
        }

        PreprocessResult preprocessed = new ShaderPreprocessor(effective).Preprocess(text);

        // import で取り込むモジュールの宣言を見えるようにする (SlangModules)。モジュールの関数の本体は、取り込んだ利用者のヘッダとしては読まない
        // (モジュールはそれぞれ単独で解析する)。
        HashSet<string> modules = new(StringComparer.OrdinalIgnoreCase);
        preprocessed = SlangModules.Splice(text, preprocessed, effective, modules, isStandardModule);
        Func<string, bool>? isUserInclude = options?.IsUserInclude is { } user && modules.Count > 0
            ? path => !modules.Contains(SafeFullPath(path)) && user(path)
            : options?.IsUserInclude;

        SlangParser parser = new(preprocessed.Tokens, text, isUserInclude)
        {
            UnscopedEnums = effective.Language is SlangLanguageOptions { UnscopedEnums: true },
        };
        CompilationUnitSyntax root = parser.ParseCompilationUnit(out ImmutableArray<Diagnostic> parseDiagnostics);
        SyntaxNode.WireParents(root);

        ImmutableArray<Diagnostic>.Builder diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
        diagnostics.AddRange(preprocessed.Diagnostics);
        diagnostics.AddRange(parseDiagnostics);
        diagnostics.Sort(Diagnostic.DocumentOrderComparer);

        return new ShaderSyntaxTree(text, root, preprocessed, diagnostics.ToImmutable(), effective.Language!, parser.UnanalyzedIdentifiers);
    }

    private static string SafeFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }
}
