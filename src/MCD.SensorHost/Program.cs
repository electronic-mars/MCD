using System.Diagnostics;
using Mcd.SensorHost;
using Mcd.Sensors.Host;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// The service's three lives: installed and started by "--install" (run
// elevated, which is the one time rights are asked for), removed by
// "--uninstall", and otherwise run - as a Windows service when the service
// controller started it, as a console program when a person did.
switch (args.Length > 0 ? args[0] : string.Empty)
{
    case "--install":
        return ServiceInstaller.Install();

    case "--uninstall":
        return ServiceInstaller.Uninstall();
}

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options => options.ServiceName = ServiceInstaller.ServiceName);
builder.Services.AddSingleton<Readings>();
builder.Services.AddHostedService<Reader>();
builder.Services.AddHostedService<PipeServer>();

builder.Logging.AddEventLog(settings => settings.SourceName = ServiceInstaller.ServiceName);

await builder.Build().RunAsync();
return 0;

namespace Mcd.SensorHost
{
    /// <summary>Puts the service in, or takes it out, with sc.exe - which is what an installer would do too.</summary>
    /// <remarks>
    /// The service runs as the system, so the files it runs from must be ones
    /// only an administrator can change. The program is usually installed for
    /// one person, into a folder that person can write to: a service pointed
    /// there let anything running as that person put its own code in the
    /// service's place and be run as the system at the next start. So the
    /// service is copied, at the one moment it has the rights to, into a
    /// folder of its own under Program Files, and registered from there.
    /// </remarks>
    internal static class ServiceInstaller
    {
        public const string ServiceName = HostService.Name;

        /// <summary>Where the service runs from: writable by administrators only, like everything under Program Files.</summary>
        private static string Home => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MasterControlDock Sensors");

        public static int Install()
        {
            string own = Environment.ProcessPath ?? throw new InvalidOperationException("no own path");
            string exe = Path.Combine(Home, Path.GetFileName(own));

            // Stopped first, or its file is held open and cannot be replaced,
            // and the new one cannot be started.
            if (!Stop())
            {
                return ServiceDidNotStop;
            }

            if (!string.Equals(own, exe, StringComparison.OrdinalIgnoreCase))
            {
                Clear();
                Directory.CreateDirectory(Home);
                File.Copy(own, exe, overwrite: true);
            }

            // Quoted inside the argument: sc takes the outer quotes off, and a
            // path with a space left unquoted is a path Windows tries in
            // pieces - "C:\Program.exe" first.
            int created = Sc($"create {ServiceName} binPath= \"\\\"{exe}\\\"\" start= auto DisplayName= \"Master Control Dock Sensors\"");

            // Already there: repointed, so an upgrade or a service registered
            // by an older version from somewhere else ends up here.
            if (created == 1073)
            {
                created = Sc($"config {ServiceName} binPath= \"\\\"{exe}\\\"\" start= auto");
            }

            if (created != 0)
            {
                return created;
            }

            Sc($"description {ServiceName} \"Reads the processor's and the memory's temperatures for Master Control Dock, through the PawnIO driver.\"");
            return Sc($"start {ServiceName}");
        }

        public static int Uninstall()
        {
            Stop();
            int deleted = Sc($"delete {ServiceName}");
            Clear();
            return deleted;
        }

        /// <summary>ERROR_SERVICE_REQUEST_TIMEOUT, for whoever reads the exit code.</summary>
        private const int ServiceDidNotStop = 1053;

        /// <summary>Stops the service and waits for its process to end: sc answers as soon as the stop has been asked for.</summary>
        /// <remarks>
        /// Watched by the file the service is registered with, wherever that
        /// is: versions before 0.1.19 ran it from the program's own folder.
        /// Windows lets nobody write to a program that is running.
        /// </remarks>
        /// <returns>False when it is still running half a minute later.</returns>
        private static bool Stop()
        {
            Sc($"stop {ServiceName}");

            string? file = HostService.RunsFrom;

            for (int tries = 0; File.Exists(file); tries++)
            {
                try
                {
                    using var held = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None);
                    return true;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (tries == 120)
                    {
                        return false;
                    }

                    Thread.Sleep(250);
                }
            }

            return true;
        }

        /// <summary>Removes the service's folder, whatever version filled it.</summary>
        private static void Clear()
        {
            try
            {
                Directory.Delete(Home, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Not there, or something in it is held. Left behind it is
                // harmless: only administrators can change it.
            }
        }

        private static int Sc(string arguments)
        {
            using Process process = Process.Start(new ProcessStartInfo("sc.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            }) ?? throw new InvalidOperationException("sc.exe did not start");

            process.WaitForExit();
            return process.ExitCode;
        }
    }
}
