using Serilog;
using Serilog.Events;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSV.SynthV2;

/// <summary>同时写到宿主 Serilog（App 日志文件）和 stderr，方便定位问题。</summary>
internal static class AppLog
{
    public static void Info(string message) => Write(LogEventLevel.Information, message);

    public static void Warn(string message) => Write(LogEventLevel.Warning, message);

    private static void Write(LogEventLevel level, string message)
    {
        try
        {
            Log.Write(level, "[OpenSV.SynthV2] {Message}", message);
        }
        catch
        {
            // 宿主日志不可用时退回 stderr
        }
        try
        {
            Console.Error.WriteLine($"[OpenSV.SynthV2] {level} {message}");
        }
        catch
        {
            // 日志失败不影响合成
        }
    }
}
