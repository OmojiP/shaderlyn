using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Shaderlyn.Cli;

/// <summary>DXC に組み込まれたヘッダ (<c>&lt;dx/linalg.h&gt;</c> など) を、利用者の DXC から取り出して書き出す (<c>--dxc-generate</c>)。</summary>
/// <remarks>
/// <para>
/// DXC は、<c>-I</c> の場所で見つからない山括弧の取り込みを、dxcompiler の中に文字列のまま持つヘッダで解決する。
/// 名前と中身を結ぶ表は文字列として残らないので、次の並びから対応を決める。
/// ヘッダの中身はひと続きに並び、その直後に名前がアルファベット順に並ぶ。
/// 名前の並びには、ほかの文字列と共有されて現れない名前がある (<c>enable_if</c>) ので、中身の <c>#include &lt;…&gt;</c> から補う。
/// </para>
/// <para>
/// 対応が正しいかは dxc で確かめる。組み込みのヘッダを取り込んだ前処理の結果と、
/// 書き出したファイルを <c>-I</c> で優先させた前処理の結果が、すべてのヘッダで一致しなければ失敗にする。
/// </para>
/// </remarks>
internal static partial class DxcHeaderGenerator
{
    /// <summary>取り出したヘッダ 1 つ。</summary>
    /// <param name="Name">取り込みに書く名前 (<c>dx/linalg.h</c>)。</param>
    /// <param name="Content">中身。</param>
    internal sealed record Header(string Name, string Content);

    /// <summary>DXC の場所 (フォルダー・dxc の実行ファイル・dxcompiler のどれか) から、dxcompiler と dxc の実行ファイルを探す。</summary>
    /// <param name="location">設定ファイルの <c>hlsl: dxc</c>。<see langword="null"/> なら PATH の dxc を探す。</param>
    /// <returns>見つかった dxcompiler と dxc。見つからなければ <see langword="null"/>。</returns>
    public static (string Compiler, string Executable)? Locate(string? location)
    {
        string library = OperatingSystem.IsWindows() ? "dxcompiler.dll" : OperatingSystem.IsMacOS() ? "libdxcompiler.dylib" : "libdxcompiler.so";
        string executable = OperatingSystem.IsWindows() ? "dxc.exe" : "dxc";

        IEnumerable<string> directories = location is null
            ? (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            : File.Exists(location)
                ? [Path.GetDirectoryName(Path.GetFullPath(location))!]
                : [location, Path.Combine(location, "bin"), Path.Combine(location, "bin", "x64"), Path.Combine(location, "lib")];

        foreach (string directory in directories)
        {
            // Linux のリリースは bin に dxc、lib に libdxcompiler.so を置く。
            string[] libraryCandidates = [Path.Combine(directory, library), Path.Combine(directory, "..", "lib", library)];
            string candidateExecutable = Path.Combine(directory, executable);

            if (File.Exists(candidateExecutable) && libraryCandidates.FirstOrDefault(File.Exists) is { } found)
            {
                return (Path.GetFullPath(found), Path.GetFullPath(candidateExecutable));
            }
        }

        return null;
    }

    /// <summary>dxcompiler の中から、組み込みのヘッダを取り出す。</summary>
    /// <param name="compilerPath">dxcompiler のパス。</param>
    /// <param name="error">取り出せなかった理由。</param>
    /// <returns>取り出したヘッダ。取り出せなければ <see langword="null"/>。</returns>
    public static IReadOnlyList<Header>? Extract(string compilerPath, out string? error)
    {
        byte[] bytes = File.ReadAllBytes(compilerPath);
        List<(int Start, int Length)> segments = Segments(bytes);

        // 名前の形の文字列が 3 つ以上続き、その直前に複数行の長い文字列 (ヘッダの中身) が続く所を探す。
        for (int i = 0; i < segments.Count; i++)
        {
            int names = 0;

            while (i + names < segments.Count && IsName(bytes, segments[i + names]))
            {
                names++;
            }

            if (names < 3)
            {
                continue;
            }

            int first = i;

            while (first > 0 && IsContent(bytes, segments[first - 1]))
            {
                first--;
            }

            List<string> contents = [.. segments[first..i].Select(segment => Encoding.UTF8.GetString(bytes, segment.Start, segment.Length))];
            SortedSet<string> found = new(segments[i..(i + names)].Select(segment => Encoding.ASCII.GetString(bytes, segment.Start, segment.Length)), StringComparer.Ordinal);

            foreach (string content in contents)
            {
                foreach (Match include in IncludePattern().Matches(content))
                {
                    found.Add(include.Groups[1].Value.Replace('\\', '/'));
                }
            }

            if (contents.Count >= 2 && found.Count == contents.Count)
            {
                error = null;
                return [.. found.Zip(contents, (name, content) => new Header(name, content))];
            }

            i += names - 1;
        }

        error = "dxcompiler の中に組み込みのヘッダが見つかりませんでした。";
        return null;
    }

    /// <summary>取り出したヘッダを書き出す。</summary>
    /// <param name="headers">ヘッダ。</param>
    /// <param name="outputDirectory">書き出す先。</param>
    public static void Write(IReadOnlyList<Header> headers, string outputDirectory)
    {
        foreach (Header header in headers)
        {
            string path = Path.Combine(outputDirectory, header.Name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, header.Content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }

    /// <summary>取り出したヘッダが、現在の DXC の組み込みのヘッダと一致するかを確認する。</summary>
    /// <param name="generatedDirectory">設定ファイルの <c>hlsl: generated</c>。</param>
    /// <param name="location">設定ファイルの <c>hlsl: dxc</c>。</param>
    /// <returns>一致しない場合に利用者へ伝える文。一致する場合と、DXC が存在しないか、組み込みのヘッダを持たない場合は <see langword="null"/>。</returns>
    /// <remarks>バージョン管理に含めると改行が変わる場合があるため、改行の違いは無視する。</remarks>
    public static string? DescribeMismatch(string generatedDirectory, string? location)
    {
        if (Locate(location) is not { } dxc || Extract(dxc.Compiler, out _) is not { } headers)
        {
            return null;
        }

        int changed = headers.Count(header =>
        {
            string path = Path.Combine(generatedDirectory, header.Name.Replace('/', Path.DirectorySeparatorChar));
            return !File.Exists(path) || Normalize(File.ReadAllText(path)) != Normalize(header.Content);
        });

        return changed == 0
            ? null
            : $"hlsl: generated のヘッダのうち {changed} 個が、DXC の組み込みのヘッダと一致しません ({dxc.Compiler})。" + Environment.NewLine
                + "DXC を更新した場合は、--dxc-generate で再生成してください。";

        static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>書き出したヘッダが、DXC の組み込みのヘッダと同じ前処理の結果になるかを dxc で確かめる。</summary>
    /// <param name="executable">dxc の実行ファイル。</param>
    /// <param name="headers">ヘッダ。</param>
    /// <param name="outputDirectory">書き出した先。</param>
    /// <param name="error">一致しなかったヘッダと理由。</param>
    /// <returns>すべて一致すれば <see langword="true"/>。</returns>
    /// <remarks>
    /// SPIR-V 向けのヘッダ (<c>vk/…</c>) は <c>__spirv__</c> の中にあるので、<c>-spirv</c> でも比べる。
    /// dxc が誤りを出す場合 (ヘッダの <c>#error</c>) は、ヘッダの場所の表記を除いた誤りの文で比べる。
    /// </remarks>
    public static bool Verify(string executable, IReadOnlyList<Header> headers, string outputDirectory, out string? error)
    {
        string work = Path.Combine(Path.GetTempPath(), "shaderlyn-dxc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);

        try
        {
            foreach (Header header in headers)
            {
                string source = Path.Combine(work, "include.hlsl");
                File.WriteAllText(source, $"#include <{header.Name}>\n");

                foreach (string[] arguments in (string[][])[["-T", "lib_6_10", "-HV", "2021", "-enable-16bit-types"], ["-T", "cs_6_2", "-HV", "2021", "-enable-16bit-types", "-spirv", "-fspv-target-env=vulkan1.3"]])
                {
                    string builtIn = Preprocess(executable, source, arguments, null, outputDirectory);
                    string written = Preprocess(executable, source, arguments, outputDirectory, outputDirectory);

                    if (builtIn != written)
                    {
                        error = $"{header.Name} が DXC の組み込みのヘッダと一致しませんでした。";
                        return false;
                    }
                }
            }

            error = null;
            return true;
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    /// <summary>dxc で前処理だけを行い、<c>#line</c> の行を除いた結果を返す。</summary>
    /// <returns>結果。dxc が失敗すれば、ヘッダの場所の表記 (<c>&lt;built-in:hlsl&gt;/</c> と書き出した先) を除いた誤りの文。</returns>
    private static string Preprocess(string executable, string source, string[] arguments, string? includeDirectory, string outputDirectory)
    {
        string output = source + ".i";
        ProcessStartInfo start = new(executable) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add("-P");
        start.ArgumentList.Add(source);
        start.ArgumentList.Add("-Fi");
        start.ArgumentList.Add(output);

        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        if (includeDirectory is not null)
        {
            start.ArgumentList.Add("-I");
            start.ArgumentList.Add(includeDirectory);
        }

        using Process process = Process.Start(start) ?? throw new IOException($"dxc を起動できませんでした: {executable}");
        string messages = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0 || !File.Exists(output))
        {
            return "error: " + messages
                .Replace("<built-in:hlsl>/", string.Empty, StringComparison.Ordinal)
                .Replace(outputDirectory + Path.DirectorySeparatorChar, string.Empty, StringComparison.OrdinalIgnoreCase)
                .Replace(outputDirectory + "/", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Replace('\\', '/');
        }

        string text = string.Join('\n', File.ReadAllLines(output).Where(line => !line.StartsWith("#line", StringComparison.Ordinal)));
        File.Delete(output);
        return text;
    }

    /// <summary>NUL で区切った文字列の位置と長さを、前から順に返す。</summary>
    private static List<(int Start, int Length)> Segments(byte[] bytes)
    {
        List<(int Start, int Length)> segments = [];
        int start = 0;

        for (int i = 0; i <= bytes.Length; i++)
        {
            if (i == bytes.Length || bytes[i] == 0)
            {
                if (i > start)
                {
                    segments.Add((start, i - start));
                }

                start = i + 1;
            }
        }

        return segments;
    }

    /// <summary>組み込みのヘッダの名前の形の文字列か。</summary>
    private static bool IsName(byte[] bytes, (int Start, int Length) segment)
        => segment.Length <= 128
           && bytes.AsSpan(segment.Start, segment.Length).IndexOfAnyExceptInRange((byte)0x20, (byte)0x7e) < 0
           && NamePattern().IsMatch(Encoding.ASCII.GetString(bytes, segment.Start, segment.Length));

    /// <summary>ヘッダの中身らしい文字列 (100 バイト以上で、改行と <c>#</c> を含む) か。</summary>
    private static bool IsContent(byte[] bytes, (int Start, int Length) segment)
    {
        ReadOnlySpan<byte> span = bytes.AsSpan(segment.Start, segment.Length);
        return segment.Length >= 100 && span.Contains((byte)'\n') && span.Contains((byte)'#');
    }

    /// <summary>組み込みのヘッダの名前の形 (<c>enable_if</c>・<c>dx/linalg.h</c>・<c>vk/khr/cooperative_matrix.impl</c>)。</summary>
    [GeneratedRegex(@"^[a-z][a-z0-9_]*(/[a-z][a-z0-9_]*)*(\.(h|impl))?$")]
    private static partial Regex NamePattern();

    /// <summary>ヘッダの中の山括弧の取り込み。</summary>
    [GeneratedRegex(@"^\s*#\s*include\s*<([^>]+)>", RegexOptions.Multiline)]
    private static partial Regex IncludePattern();
}
