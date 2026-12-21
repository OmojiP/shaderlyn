using System.Collections.Immutable;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Core.Analysis;

/// <summary>ルールを実装するアナライザの基底クラス。</summary>
/// <remarks>
/// 同じインスタンスで複数のファイルを並行に解析するため、ファイルごとの状態をフィールドに保持しない。
/// ファイルごとの状態は <see cref="AnalysisContext.RegisterAnalysisStartAction"/> で作成する。
/// </remarks>
public abstract class DiagnosticAnalyzer
{
    /// <summary>このアナライザが報告するルールの一覧。一覧にないルールを報告すると <c>TOOL0005</c> が報告される。</summary>
    public abstract ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; }

    /// <summary>解析アクションを登録する。ドライバの構築時に一度だけ呼び出される。</summary>
    public abstract void Initialize(AnalysisContext context);
}
