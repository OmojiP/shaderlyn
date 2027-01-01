# ShaderCompileWorker をデバッガーとして並列に起動し、OutputDebugString に出る結果を集めて JSON に書く。unreal.mjs が呼び出す。
# 直接のコンパイルでは、終了コードも標準出力も誤りを表さない。コンパイラの異常終了も出力に残らないため、例外から判定して「CRASH: <コード>」の行を加える。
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
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

public static class ShaderCompileWorker
{
    private const int BufferSize = 4096;
    private const int TimeoutSeconds = 120;

    /// <summary>プロセスごとの出力。ほかのプロセスの出力も届くため、使用するのは起動したプロセスのものだけ。</summary>
    private static readonly Dictionary<uint, StringBuilder> Texts = new Dictionary<uint, StringBuilder>();

    // エンジンの起動時の記録で、コンパイルの結果ではない行。
    private static readonly Regex Noise = new Regex(@"^\[\d{4}\.|^\s*$|TargetPlatformManager|Failed to find game directory|^Log[A-Z]\w+:");

    private sealed class Job
    {
        public int Index;
        public IntPtr Handle;
        public DateTime Start = DateTime.Now;
        public bool Ended;
        public string Extra = "";
    }

    public static void Run(string worker, string[] lines, string output, int jobs)
    {
        var running = new Dictionary<uint, Job>();
        var results = new string[lines.Length];
        var data = new byte[256];
        int next = 0;
        var opened = new ManualResetEvent(false);
        new Thread(() => ReadOutput(opened)) { IsBackground = true }.Start();
        opened.WaitOne();

        while (next < lines.Length || running.Count > 0)
        {
            while (running.Count < jobs && next < lines.Length)
            {
                Job job = new Job { Index = next };
                running.Add(Start(worker, lines[next++].Split('\t'), job), job);
            }

            if (WaitForDebugEvent(data, 1000))
            {
                uint id = BitConverter.ToUInt32(data, 4);
                uint result = Handle(running[id], data);
                ContinueDebugEvent(id, BitConverter.ToUInt32(data, 8), result);

                if (BitConverter.ToInt32(data, 0) == ExitProcess)
                {
                    Job job = running[id];
                    results[job.Index] = string.Join("\n", (Take(id) + job.Extra).Split('\n').Where(l => !Noise.IsMatch(l)));
                    CloseHandle(job.Handle);
                    running.Remove(id);
                }
            }

            foreach (Job job in running.Values)
            {
                if (!job.Ended && (DateTime.Now - job.Start).TotalSeconds > TimeoutSeconds)
                {
                    job.Ended = true;
                    job.Extra = "\nTIMEOUT\n";
                    TerminateProcess(job.Handle, 1);
                }
            }
        }

        File.WriteAllText(output, "[\n" + string.Join(",\n", results.Select(r => "{\"output\":" + Quote(r ?? "") + "}")) + "\n]\n");
    }

    private const int Exception = 1, CreateProcessEvent = 3, ExitProcess = 5, LoadDll = 6;
    private const uint Continue = 0x00010002, NotHandled = 0x80010001;

    /// <summary>デバッグのイベントを 1 つ処理し、再開の方法を返す。data は DEBUG_EVENT で、共用体は 16 バイト目から始まる。</summary>
    private static uint Handle(Job job, byte[] data)
    {
        switch (BitConverter.ToInt32(data, 0))
        {
            case CreateProcessEvent:
                CloseHandle((IntPtr)BitConverter.ToInt64(data, 16));
                HideDebugger(job.Handle);
                return Continue;
            case LoadDll:
                CloseHandle((IntPtr)BitConverter.ToInt64(data, 16));
                return Continue;
            case Exception:
                uint code = BitConverter.ToUInt32(data, 16);

                // 0xC0000000 以上はアクセス違反・スタックの不足など。C++ の例外 (0xE06D7363) は、コンパイラが通常の処理で使用する。
                if (code >= 0xC0000000 && code < 0xE0000000 && !job.Ended)
                {
                    job.Ended = true;
                    job.Extra = "\nCRASH: 0x" + code.ToString("X8") + "\n";
                    TerminateProcess(job.Handle, 1);
                }

                return code == 0x80000003 ? Continue : NotHandled;
            default:
                return Continue;
        }
    }

    /// <summary>
    /// PEB の BeingDebugged を消す。デバッガーを認識すると、通常の起動では成功するコンパイルが異常終了する場合がある。
    /// 消すと OutputDebugString の出力はデバッガーに届かないため、ReadOutput で取得する。
    /// </summary>
    private static void HideDebugger(IntPtr process)
    {
        var information = new IntPtr[6];
        int length;
        IntPtr written;
        NtQueryInformationProcess(process, 0, information, IntPtr.Size * information.Length, out length);
        WriteProcessMemory(process, (IntPtr)(information[1].ToInt64() + 2), new byte[1], (IntPtr)1, out written);
    }

    /// <summary>OutputDebugString の共有メモリーを読み取り続ける。</summary>
    private static void ReadOutput(ManualResetEvent opened)
    {
        bool created;

        using (var memory = MemoryMappedFile.CreateOrOpen("DBWIN_BUFFER", BufferSize))
        using (var ready = new EventWaitHandle(false, EventResetMode.AutoReset, "DBWIN_BUFFER_READY", out created))
        using (var written = new EventWaitHandle(false, EventResetMode.AutoReset, "DBWIN_DATA_READY", out created))
        using (var view = memory.CreateViewAccessor())
        {
            ready.Set();
            opened.Set();

            while (true)
            {
                // 書き込む前に終了したプロセスがあると、書き込みを許可するイベントが失われ、ほかのプロセスが待ち続ける。
                if (!written.WaitOne(1000))
                {
                    ready.Set();
                    continue;
                }

                // 先頭の 4 バイトは、書いたプロセスの ID。
                uint source = view.ReadUInt32(0);
                var bytes = new byte[BufferSize - 4];
                view.ReadArray(4, bytes, 0, bytes.Length);
                int end = Array.IndexOf(bytes, (byte)0);

                lock (Texts)
                {
                    StringBuilder text;

                    if (!Texts.TryGetValue(source, out text))
                    {
                        Texts[source] = text = new StringBuilder();
                    }

                    text.Append(Encoding.UTF8.GetString(bytes, 0, end < 0 ? bytes.Length : end));
                }

                ready.Set();
            }
        }
    }

    /// <summary>終了したプロセスの出力を取り出す。最後の出力を読み取り中の場合があるため、少し待つ。</summary>
    private static string Take(uint id)
    {
        Thread.Sleep(20);

        lock (Texts)
        {
            StringBuilder text;
            string result = Texts.TryGetValue(id, out text) ? text.ToString() : "";
            Texts.Remove(id);
            return result;
        }
    }

    private static uint Start(string worker, string[] fields, Job job)
    {
        string arguments = "\"" + worker + "\" -directcompile -format=" + fields[0] + " -shaderPlatformName=" + fields[0] + " -entry=" + fields[2]
            + " -" + fields[1] + " \"" + fields[3] + "\" -nocrashreports";
        var startup = new byte[104];
        startup[0] = 104;
        var information = new ProcessInformation();

        // DEBUG_ONLY_THIS_PROCESS | CREATE_NO_WINDOW
        if (!CreateProcess(null, new StringBuilder(arguments), IntPtr.Zero, IntPtr.Zero, false, 0x08000002, IntPtr.Zero, null, startup, out information))
        {
            throw new System.ComponentModel.Win32Exception();
        }

        CloseHandle(information.Thread);
        job.Handle = information.Process;
        return information.ProcessId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessW")]
    private static extern bool CreateProcess(string name, StringBuilder arguments, IntPtr process, IntPtr thread, bool inherit, uint flags, IntPtr environment, string directory, byte[] startup, out ProcessInformation information);
    [DllImport("kernel32")] private static extern bool WaitForDebugEvent(byte[] data, uint milliseconds);
    [DllImport("kernel32")] private static extern bool ContinueDebugEvent(uint process, uint thread, uint status);
    [DllImport("kernel32")] private static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, IntPtr size, out IntPtr written);
    [DllImport("ntdll")] private static extern int NtQueryInformationProcess(IntPtr process, int kind, IntPtr[] information, int size, out int length);
    [DllImport("kernel32")] private static extern bool TerminateProcess(IntPtr process, uint code);
    [DllImport("kernel32")] private static extern bool CloseHandle(IntPtr handle);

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
