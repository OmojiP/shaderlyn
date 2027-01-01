namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>展開したコードの言語の設定 (<see cref="PreprocessorOptions.Language"/>)。</summary>
/// <remarks>プリプロセッサは C 系の言語に共通で、言語ごとの違いはここから読む。言語ごとの設定 (HLSL のコンパイラとバージョンなど) は、派生した型が持つ。</remarks>
public abstract record ShaderLanguageOptions
{
    /// <summary>使えない構文を報告するとき (HL0003) に、どこで使えないかを伝える名前 (<c>FXC</c> / <c>Unity</c>)。</summary>
    /// <returns>名前。</returns>
    public abstract string DescribeUnavailable();

    /// <summary>その言語に固有のプリプロセッサの指令か (Slang の <c>#language</c>)。展開には影響しないものに限る。</summary>
    /// <param name="name">指令の名前 (<c>#</c> を除く)。</param>
    /// <returns>固有の指令なら <see langword="true"/>。既定は <see langword="false"/>。</returns>
    public virtual bool IsLanguageDirective(string name) => false;

    /// <summary>条件式の <c>__has_feature(名前)</c> と <c>__has_extension(名前)</c> の値 (Slang・DXC)。その言語に無い書き方なら <see langword="null"/>。</summary>
    /// <param name="feature">機能の名前。</param>
    /// <returns>
    /// 機能があれば <see langword="true"/>、無ければ <see langword="false"/>。既定は <see langword="null"/> (読まない)。
    /// </returns>
    public virtual bool? HasFeature(string feature) => null;

    /// <summary>行番号を書かない <c>#line</c> を許すか (Slang。行番号の付け替えを元に戻す)。既定は <see langword="false"/>。</summary>
    public virtual bool AllowsBareLineDirective => false;

    /// <summary><c>#ifdef</c>・<c>#else</c>・<c>#endif</c> の余分な記述を、コンパイラがエラーにするか (Slang)。既定は <see langword="false"/> (FXC と DXC は無視する)。</summary>
    public virtual bool RejectsExtraDirectiveTokens => false;

    /// <summary>FXC のプリプロセッサの規則で検査するか。既定は <see langword="false"/>。</summary>
    /// <remarks>FXC は、可変長のマクロ、条件式の <c>%</c>・<c>~</c>・<c>&lt;&lt;</c>・<c>&gt;&gt;</c>、<c>#</c> だけの行、<c>#include</c> の余分な記述をエラーにする。</remarks>
    public virtual bool UsesFxcDirectiveRules => false;

    /// <summary>関数形式マクロの実引数を、中のマクロを展開してから区切るか (FXC)。既定は <see langword="false"/> (C の規則。展開する前に区切る)。</summary>
    /// <remarks>
    /// FXC は、実引数の中のマクロを先に展開し、展開で出てきたカンマも実引数の区切りにする。
    /// <c>#</c> と <c>##</c> の被演算子にも展開した実引数を使う (Windows SDK 10.0.26100 の fxc で確認した)。
    /// </remarks>
    public virtual bool ExpandsMacroArgumentsBeforeSplitting => false;
}
