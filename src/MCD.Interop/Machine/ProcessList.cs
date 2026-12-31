using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Win32;

namespace Mcd.Interop.Machine;

/// <summary>One process, as Windows describes it at a moment.</summary>
/// <param name="Id">Its number, which Windows gives to another process once this one has gone.</param>
/// <param name="Started">When it started; with the number, what tells two processes apart.</param>
/// <param name="File">The program file without its folder: "chrome.exe".</param>
/// <param name="Busy">Processor time it has used since it started, in ticks of 100 ns, all cores together.</param>
/// <param name="Memory">Memory nobody else shares, held in RAM now, in bytes: the private working set.</param>
public readonly record struct ProcessSample(uint Id, long Started, string File, long Busy, long Memory);

/// <summary>Every process at one moment.</summary>
/// <param name="At">The moment, on the <see cref="Stopwatch"/>'s clock.</param>
public sealed record ProcessSnapshot(long At, ImmutableArray<ProcessSample> All);

/// <summary>
/// Reads every process of the machine in one call.
/// </summary>
/// <remarks>
/// <para>
/// One question to the system rather than one per process. It is cheaper, and
/// it is complete: a process of the system's, or one running as administrator,
/// refuses to be opened by an ordinary program, but is in this list with its
/// times and its memory like any other. A list made by opening them one by one
/// would leave the antivirus out on the day it is the one to blame.
/// </para>
/// <para>
/// Not for two threads at once: the buffer, about a megabyte, is kept from one
/// reading to the next and goes with the object.
/// </para>
/// </remarks>
public sealed unsafe class ProcessList
{
    private const int SystemProcessInformation = 5;
    private const int SystemProcessIdInformation = 88;
    private const int LengthMismatch = unchecked((int)0xC0000004);

    /// <summary>
    /// What the program files call themselves, by path: it does not change
    /// while they run, and reading it means opening the file.
    /// </summary>
    private static readonly ConcurrentDictionary<string, string?> Said = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<(uint, long), string> _names = [];
    private readonly (string Device, string Letter)[] _drives = Drives();
    private byte[] _buffer = new byte[1024 * 1024];

    /// <summary>The processes running now; null when Windows will not say.</summary>
    public ProcessSnapshot? Read()
    {
        while (true)
        {
            fixed (byte* start = _buffer)
            {
                int status = NtQuerySystemInformation(SystemProcessInformation, start, (uint)_buffer.Length, out uint needed);

                if (status == LengthMismatch)
                {
                    // With room to spare: more can start before the next try.
                    _buffer = new byte[needed + (128 * 1024)];
                    continue;
                }

                return status < 0 ? null : new ProcessSnapshot(Stopwatch.GetTimestamp(), Parse(start));
            }
        }
    }

    private static ImmutableArray<ProcessSample> Parse(byte* at)
    {
        var all = ImmutableArray.CreateBuilder<ProcessSample>(512);

        while (true)
        {
            var process = (Process*)at;

            all.Add(new ProcessSample(
                (uint)process->Id,
                process->Started,
                new string(process->Name, 0, process->NameBytes / sizeof(char)),
                process->User + process->Kernel,
                process->PrivateWorkingSet));

            if (process->Next == 0)
            {
                return all.ToImmutable();
            }

            at += process->Next;
        }
    }

    /// <summary>
    /// What a process is called: the name its program gives itself, in the
    /// language of Windows - what Task Manager shows - or its file's.
    /// </summary>
    public string NameOf(ProcessSample process)
    {
        if (!_names.TryGetValue((process.Id, process.Started), out string? name))
        {
            string? said = PathOf(process.Id) is { } path ? Said.GetOrAdd(path, Description) : null;
            _names[(process.Id, process.Started)] = name = said ?? Path.GetFileNameWithoutExtension(process.File);
        }

        return name;
    }

    private static string? Description(string path)
    {
        try
        {
            string? said = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
            return string.IsNullOrEmpty(said) ? null : said;
        }
        catch (FileNotFoundException)
        {
            // Replaced by its own update while it runs.
            return null;
        }
    }

    /// <summary>
    /// The program file of a process with its folder, or null where there is
    /// none, as for the system itself.
    /// </summary>
    /// <remarks>
    /// Asked of the system by number, not of the process: opening one that
    /// belongs to the system is refused, and its file is no secret.
    /// </remarks>
    public string? PathOf(uint id)
    {
        const int Room = 32 * 1024;
        char[] text = new char[Room];

        fixed (char* start = text)
        {
            var asked = new ProcessFile { Id = (nint)id, NameRoom = (Room - 1) * sizeof(char), Name = start };

            if (NtQuerySystemInformation(SystemProcessIdInformation, &asked, (uint)sizeof(ProcessFile), out _) < 0
                || asked.NameBytes == 0)
            {
                return null;
            }

            return WithLetter(new string(start, 0, asked.NameBytes / sizeof(char)));
        }
    }

    /// <summary>"\Device\HarddiskVolume3\Windows" the way people write it: "C:\Windows".</summary>
    private string? WithLetter(string path)
    {
        foreach ((string device, string letter) in _drives)
        {
            if (path.StartsWith(device, StringComparison.OrdinalIgnoreCase))
            {
                return letter + path[device.Length..];
            }
        }

        return null;
    }

    /// <summary>What the system calls each drive, with the backslash that ends it: "\Device\HarddiskVolume3\" is "C:\".</summary>
    private static (string Device, string Letter)[] Drives()
    {
        var found = new List<(string, string)>();
        char* target = stackalloc char[512];

        foreach (string drive in Environment.GetLogicalDrives())
        {
            fixed (char* name = drive[..2])
            {
                if (PInvoke.QueryDosDevice(name, target, 512) != 0)
                {
                    found.Add((new string(target) + "\\", drive));
                }
            }
        }

        return [.. found];
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int what, void* into, uint length, out uint needed);

    /// <summary>SYSTEM_PROCESS_INFORMATION up to the last field read here; its threads follow it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Process
    {
        public uint Next;
        public uint Threads;
        public long PrivateWorkingSet;
        public uint HardFaults;
        public uint MostThreads;
        public ulong Cycles;
        public long Started;
        public long User;
        public long Kernel;
        public ushort NameBytes;
        public ushort NameRoom;
        public char* Name;
        public int Priority;
        public nint Id;
    }

    /// <summary>SYSTEM_PROCESS_ID_INFORMATION.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessFile
    {
        public nint Id;
        public ushort NameBytes;
        public ushort NameRoom;
        public char* Name;
    }
}
