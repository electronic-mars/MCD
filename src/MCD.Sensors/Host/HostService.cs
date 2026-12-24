using System.Diagnostics;
using Microsoft.Win32;

namespace Mcd.Sensors.Host;

/// <summary>The sensor service as Windows has it registered.</summary>
public static class HostService
{
    public const string Name = "MasterControlDockSensors";

    /// <summary>The file it is registered to run from, or null when there is no such service.</summary>
    public static string? RunsFrom =>
        (Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\" + Name, "ImagePath", null) as string)?.Trim('"');

    /// <summary>Whether the service on this machine is older than the one in <paramref name="shipped"/>.</summary>
    /// <remarks>
    /// The program updates itself without asking for rights, and the service
    /// cannot be touched without them: it stays the version it was put in as
    /// until somebody agrees to replace it.
    /// </remarks>
    public static bool OlderThan(string shipped) =>
        RunsFrom is { } running && File.Exists(running) && File.Exists(shipped) && VersionOf(running) < VersionOf(shipped);

    private static Version VersionOf(string file)
    {
        FileVersionInfo info = FileVersionInfo.GetVersionInfo(file);
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    }
}
