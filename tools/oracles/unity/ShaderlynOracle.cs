using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>フォルダーの .shader を Unity でコンパイルし、メッセージを JSON に書き出す。unity.mjs がプロジェクトに置いて実行する。</summary>
/// <remarks>
/// <c>Unity -batchmode -projectPath P -executeMethod ShaderlynOracle.Run -oracleFolder Assets/Oracle -oraclePlatforms D3D,Vulkan -oracleOut result.json</c>
/// D3D の結果は、起動したときのグラフィックス API (<c>-force-d3d11</c> か <c>-force-d3d12</c>) のもの。
/// </remarks>
public static class ShaderlynOracle
{
    private static readonly ShaderType[] Stages = { ShaderType.Vertex, ShaderType.Fragment, ShaderType.Geometry, ShaderType.Hull, ShaderType.Domain, ShaderType.RayTracing };

    public static void Run()
    {
        int exitCode = 0;

        try
        {
            string[] paths = AssetDatabase.FindAssets("t:Shader", new[] { Argument("-oracleFolder") })
                .Select(AssetDatabase.GUIDToAssetPath).Where(p => p.EndsWith(".shader", StringComparison.OrdinalIgnoreCase)).Distinct().OrderBy(p => p, StringComparer.Ordinal).ToArray();
            string[] platforms = Argument("-oraclePlatforms").Split(',');
            List<string> files = new List<string>();

            foreach (string path in paths)
            {
                files.Add(Quote(path) + ": [" + string.Join(",\n  ", Compile(path, platforms)) + "]");
            }

            File.WriteAllText(Argument("-oracleOut"),
                "{ \"tool\": " + Quote("Unity " + Application.unityVersion) + ", \"platforms\": [" + string.Join(", ", platforms.Select(Quote)) + "], \"files\": {\n" + string.Join(",\n", files) + "\n} }\n",
                new UTF8Encoding(false));
        }
        catch (Exception e)
        {
            Debug.LogException(e);
            exitCode = 1;
        }

        EditorApplication.Exit(exitCode);
    }

    private static IEnumerable<string> Compile(string path, string[] platforms)
    {
        Shader shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
        HashSet<string> messages = new HashSet<string>();

        if (shader == null)
        {
            return new[] { Message("import", "", "Error", "シェーダーを読み込めません", "", 0) };
        }

        foreach (ShaderMessage m in ShaderUtil.GetShaderMessages(shader))
        {
            messages.Add(Message("import", "", m.severity.ToString(), m.message, m.file, m.line));
        }

        ShaderData data = ShaderUtil.GetShaderData(shader);

        for (int s = 0; s < data.SubshaderCount; s++)
        {
            ShaderData.Subshader subshader = data.GetSubshader(s);

            for (int p = 0; p < subshader.PassCount; p++)
            {
                ShaderData.Pass pass = subshader.GetPass(p);
                List<string[]> variants = Variants(pass.SourceCode);

                foreach (ShaderType stage in Stages.Where(pass.HasShaderStage))
                {
                    foreach (string platform in platforms)
                    {
                        foreach (string[] keywords in variants)
                        {
                            ShaderData.VariantCompileInfo info = pass.CompileVariant(stage, keywords,
                                (ShaderCompilerPlatform)Enum.Parse(typeof(ShaderCompilerPlatform), platform), BuildTarget.StandaloneWindows64);

                            // メッセージのない失敗 (必要な機能を満たさない場合など) は、コンパイルの対象にならなかったものとして区別する。
                            if (!info.Success && !(info.Messages ?? new ShaderMessage[0]).Any(m => m.severity == ShaderCompilerMessageSeverity.Error))
                            {
                                messages.Add(Message(platform, string.Join(" ", keywords), "NotCompiled", stage.ToString(), "", 0));
                            }

                            foreach (ShaderMessage m in info.Messages ?? new ShaderMessage[0])
                            {
                                messages.Add(Message(platform, string.Join(" ", keywords), m.severity.ToString(), m.message, m.file, m.line));
                            }
                        }
                    }
                }
            }
        }

        return messages;
    }

    /// <summary>パスのキーワードの組み合わせ。#pragma の 1 行から 1 つずつ選ぶ。</summary>
    /// <remarks>多すぎる場合は、既定の構成から 1 行ずつ変えたものにする。取り込んだファイルの #pragma は対象にしない。</remarks>
    private static List<string[]> Variants(string source)
    {
        List<string[]> sets = new List<string[]>();

        foreach (Match match in Regex.Matches(source ?? "", @"^[ \t]*#[ \t]*pragma[ \t]+(multi_compile|shader_feature)(\w*)[ \t]*([^\r\n/]*)", RegexOptions.Multiline))
        {
            string kind = match.Groups[2].Value;
            string[] names = match.Groups[3].Value.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).Select(n => n.Trim('_').Length == 0 ? "" : n).ToArray();

            if (kind == "_fog")
            {
                names = new[] { "", "FOG_LINEAR", "FOG_EXP", "FOG_EXP2" };
            }
            else if (kind == "_instancing")
            {
                names = new[] { "", "INSTANCING_ON" };
            }
            else if (match.Groups[1].Value == "shader_feature" && names.Length == 1)
            {
                names = new[] { "", names[0] };
            }

            if (names.Length > 0)
            {
                sets.Add(names);
            }
        }

        IEnumerable<string[]> variants = new[] { new string[0] };
        long count = sets.Aggregate(1L, (n, s) => Math.Min(n * s.Length, int.MaxValue));

        if (count <= 64)
        {
            variants = sets.Aggregate(variants, (all, set) => all.SelectMany(v => set.Select(n => v.Append(n).ToArray())));
        }
        else
        {
            variants = new[] { sets.Select(s => s[0]).ToArray() }
                .Concat(sets.SelectMany((set, i) => set.Skip(1).Select(n => sets.Select((s, j) => j == i ? n : s[0]).ToArray())));
        }

        return variants.Select(v => v.Where(n => n.Length > 0).Distinct().ToArray()).GroupBy(v => string.Join(" ", v)).Select(g => g.First()).ToList();
    }

    private static string Message(string platform, string keywords, string severity, string message, string file, int line)
        => "{ \"platform\": " + Quote(platform) + ", \"keywords\": " + Quote(keywords) + ", \"severity\": " + Quote(severity) + ", \"line\": " + line
           + ", \"file\": " + Quote(file ?? "") + ", \"message\": " + Quote(message) + " }";

    private static string Quote(string text)
    {
        StringBuilder result = new StringBuilder("\"");

        foreach (char c in text)
        {
            result.Append(c == '"' || c == '\\' ? "\\" + c : c < ' ' ? "\\u" + ((int)c).ToString("x4") : c.ToString());
        }

        return result.Append('"').ToString();
    }

    private static string Argument(string name)
    {
        string[] all = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(all, name);
        return index >= 0 && index + 1 < all.Length ? all[index + 1] : throw new ArgumentException(name + " を指定してください。");
    }
}
