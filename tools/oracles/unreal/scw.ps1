# ShaderCompileWorker を並列に起動し、OutputDebugString に出る結果を集めて JSON に書く。unreal.mjs が呼び出す。
# 直接のコンパイルでは、終了コードも標準出力も誤りを表さない。
param(
    [string]$List,  # 1 行に「形式<TAB>ステージ<TAB>エントリポイント<TAB>絶対パス」
    [string]$Out,
    [int]$Jobs = 4
)

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

public static class ShaderCompileWorker
{
    private const int BufferSize = 4096;
    private const int TimeoutSeconds = 120;

    // エンジンの起動時の記録で、コンパイルの結果ではない行。
    private static readonly Regex Noise = new Regex(@"^\[\d{4}\.|^\s*$|TargetPlatformManager|Failed to find game directory|^Log[A-Z]\w+:");

    public static void Run(string worker, string[] lines, string output, int jobs)
    {
        var texts = new Dictionary<int, StringBuilder>();
        var running = new List<KeyValuePair<Process, int>>();
        var results = new string[lines.Length];
        int next = 0;
        bool created;

        using (var memory = MemoryMappedFile.CreateOrOpen("DBWIN_BUFFER", BufferSize))
        using (var ready = new EventWaitHandle(false, EventResetMode.AutoReset, "DBWIN_BUFFER_READY", out created))
        using (var data = new EventWaitHandle(false, EventResetMode.AutoReset, "DBWIN_DATA_READY", out created))
        using (var view = memory.CreateViewAccessor())
        {
            ready.Set();

            while (next < lines.Length || running.Count > 0)
            {
                while (running.Count < jobs && next < lines.Length)
                {
                    Process process = Start(worker, lines[next].Split('\t'));
                    texts[process.Id] = new StringBuilder();
                    running.Add(new KeyValuePair<Process, int>(process, next++));
                }

                if (data.WaitOne(50))
                {
                    // 先頭の 4 バイトは、書いたプロセスの ID。ほかのプロセスの出力は捨てる。
                    int source = view.ReadInt32(0);
                    var bytes = new byte[BufferSize - 4];
                    view.ReadArray(4, bytes, 0, bytes.Length);
                    int end = Array.IndexOf(bytes, (byte)0);
                    StringBuilder text;

                    if (texts.TryGetValue(source, out text))
                    {
                        text.Append(Encoding.UTF8.GetString(bytes, 0, end < 0 ? bytes.Length : end));
                    }

                    ready.Set();
                    continue;
                }

                foreach (var item in running.ToArray())
                {
                    if (!item.Key.HasExited)
                    {
                        if ((DateTime.Now - item.Key.StartTime).TotalSeconds > TimeoutSeconds)
                        {
                            item.Key.Kill();
                            texts[item.Key.Id].Append("\nTIMEOUT\n");
                        }

                        continue;
                    }

                    results[item.Value] = string.Join("\n", texts[item.Key.Id].ToString().Split('\n').Where(l => !Noise.IsMatch(l)));
                    texts.Remove(item.Key.Id);
                    running.Remove(item);
                }
            }
        }

        File.WriteAllText(output, "[\n" + string.Join(",\n", results.Select(r => "{\"output\":" + Quote(r ?? "") + "}")) + "\n]\n");
    }

    private static Process Start(string worker, string[] fields)
    {
        string arguments = "-directcompile -format=" + fields[0] + " -shaderPlatformName=" + fields[0] + " -entry=" + fields[2]
            + " -" + fields[1] + " \"" + fields[3] + "\" -nocrashreports";
        return Process.Start(new ProcessStartInfo(worker, arguments) { UseShellExecute = false, CreateNoWindow = true });
    }

    private static string Quote(string text)
    {
        var builder = new StringBuilder("\"");

        foreach (char c in text)
        {
            if (c == '"' || c == '\\')
            {
                builder.Append('\\').Append(c);
            }
            else if (c < 32)
            {
                builder.Append("\\u").Append(((int)c).ToString("x4"));
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.Append('"').ToString();
    }
}
'@

[ShaderCompileWorker]::Run($env:SHADERLYN_SCW, [IO.File]::ReadAllLines($List), $Out, $Jobs)
