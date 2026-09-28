using System;
using System.IO;
using System.Reflection;
using System.Text;
using Godot;
using MegaCrit.Sts2.Core.Logging;

namespace PredictEverything;

public static class ModLogger
{
    private static string? _logPath;
    private static StreamWriter? _writer;
    private static readonly object _lock = new();

    public static string ModDir => Path.GetDirectoryName(typeof(ModLogger).Assembly.Location) ?? "";

    public static void Init()
    {
        _logPath = Path.Combine(ModDir, "logs", "predict_everything.log");
        try
        {
            var dir = Path.GetDirectoryName(_logPath);
            if (dir != null) Directory.CreateDirectory(dir);
            File.WriteAllText(_logPath, "", Encoding.UTF8);  // Truncate on each run
            Open();
            // Write PID file for auto-deploy
            var pidPath = Path.Combine(dir!, "pid.txt");
            File.WriteAllText(pidPath, global::System.Environment.ProcessId.ToString());
        }
        catch
        {
            try
            {
                string exeDir = Path.GetDirectoryName(OS.GetExecutablePath()) ?? "";
                _logPath = Path.Combine(exeDir, "mods", "PredictEverything", "logs", "predict_everything.log");
                var dir = Path.GetDirectoryName(_logPath);
                if (dir != null) { Directory.CreateDirectory(dir); File.WriteAllText(_logPath, "", Encoding.UTF8); }
                Open();
                // Write PID file for auto-deploy
                var pidPath = Path.Combine(dir!, "pid.txt");
                File.WriteAllText(pidPath, global::System.Environment.ProcessId.ToString());
            }
            catch { _logPath = null; }
        }
    }

    /// <summary>
    /// Keep the file open for the whole session. Opening and closing it per line costs about a
    /// millisecond on Windows, which turns a verbose search (thousands of lines) into seconds of
    /// frozen main thread; AutoFlush keeps every line immediately readable regardless.
    /// </summary>
    private static void Open()
    {
        _writer?.Dispose();
        _writer = new StreamWriter(
            new global::System.IO.FileStream(_logPath!, global::System.IO.FileMode.Append,
                global::System.IO.FileAccess.Write, global::System.IO.FileShare.Read), Encoding.UTF8)
        { AutoFlush = true };
    }

    public static void Info(string msg) { Log.Info($"[PredictEverything] {msg}"); WriteFile("INFO", msg); }
    public static void Warn(string msg) { Log.Warn($"[PredictEverything] {msg}"); WriteFile("WARN", msg); }
    public static void Error(string msg) { Log.Error($"[PredictEverything] {msg}"); WriteFile("ERROR", msg); }
    public static void Error(string msg, Exception ex) { Log.Error($"[PredictEverything] {msg}: {ex}"); WriteFile("ERROR", $"{msg}: {ex}"); }

    private static void WriteFile(string level, string msg)
    {
        try
        {
            var line = $"{DateTime.UtcNow:HH:mm:ss.fff} [{level}] {msg}{System.Environment.NewLine}";
            lock (_lock) { _writer?.Write(line); }
        }
        catch { }
    }
}
