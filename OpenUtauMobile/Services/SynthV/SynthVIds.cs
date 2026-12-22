
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSV.SynthV2;

/// <summary>内置 SynthV 能力的身份常量。</summary>
internal static class SynthVIds
{
    public const string PluginId = "opensv.synthv2";
    public const string Installer = PluginId + ":svpk";
    public const string FlatInstaller = PluginId + ":sfpk";
    public const string SingerType = "builtin:synthv";
    public const string Provider = PluginId + ":provider";
}
