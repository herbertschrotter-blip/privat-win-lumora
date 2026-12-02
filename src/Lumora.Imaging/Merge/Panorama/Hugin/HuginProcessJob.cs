using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Lumora.Imaging.Merge.Panorama.Hugin;

/// <summary>
/// Windows-Auftrag (Job Object) für ein Hugin-Werkzeug: endet der Auftrag (Abbrechen, Zeitgrenze, Ende des Aufrufs), enden alle seine
/// Prozesse mit (<c>KILL_ON_JOB_CLOSE</c>); ein unbehandelter Ausnahmefehler beendet den Prozess sofort (<c>DIE_ON_UNHANDLED_EXCEPTION</c>).
/// Ohne Auftrag (ältere Systeme, verschachtelte Aufträge nicht erlaubt) bleibt <see cref="Process.Kill(bool)"/> mit dem ganzen Prozessbaum.
/// <para>
/// <b>Keine Fehlerberichte</b> (versteckte Bibliothek, ADR-0078 Nachtrag 0.5.59 S8): Der Auftrag allein verhindert sie nicht — <c>abort</c>,
/// <c>__fastfail</c> und /GS-Fehler gehen an ihm vorbei; gemessen legte Windows dann einen Bericht unter
/// <c>%ProgramData%\Microsoft\Windows\WER\ReportArchive</c> und einen Speicherabzug unter <c>%LOCALAPPDATA%\CrashDumps</c> ab. Deshalb startet
/// <see cref="StartWithoutErrorReports"/> jedes Werkzeug mit der Fehlerbehandlung <c>SEM_NOGPFAULTERRORBOX | SEM_FAILCRITICALERRORS</c>
/// (vom Kindprozess geerbt; nur für den Start in Lumora gesetzt und danach zurückgestellt — keine Einstellung des Systems): dann entstand
/// in denselben Fällen weder Bericht noch Abzug.
/// </para>
/// </summary>
internal sealed class HuginProcessJob : IDisposable
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x00002000;
    private const uint DieOnUnhandledException = 0x00000400;

    private nint _handle;

    private HuginProcessJob(nint handle)
    {
        _handle = handle;
    }

    private const uint SemFailCriticalErrors = 0x0001;
    private const uint SemNoGpFaultErrorBox = 0x0002;
    private const uint SemNoOpenFileErrorBox = 0x8000;

    private static readonly Lock StartLock = new();

    /// <summary>
    /// Startet einen Prozess, der die Fehlerbehandlung „ohne Fehlerbericht“ erbt: setzt sie für diesen Prozess nur um den Start herum und
    /// stellt den vorigen Wert danach wieder her (ein Start zur Zeit).
    /// </summary>
    public static Process? StartWithoutErrorReports(ProcessStartInfo info)
    {
        lock (StartLock)
        {
            var before = SetErrorMode(SemFailCriticalErrors | SemNoGpFaultErrorBox | SemNoOpenFileErrorBox);
            try
            {
                return Process.Start(info);
            }
            finally
            {
                SetErrorMode(before);
            }
        }
    }

    /// <summary>Neuer Auftrag oder null, wenn Windows keinen anlegt.</summary>
    public static HuginProcessJob? TryCreate()
    {
        try
        {
            var handle = CreateJobObject(0, null);
            if (handle == 0)
            {
                return null;
            }

            var info = new ExtendedLimitInformation { BasicLimitInformation = new BasicLimitInformation { LimitFlags = KillOnJobClose | DieOnUnhandledException } };
            var size = Marshal.SizeOf<ExtendedLimitInformation>();
            var pointer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, pointer, false);
                if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, pointer, (uint)size))
                {
                    CloseHandle(handle);
                    return null;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(pointer);
            }

            return new HuginProcessJob(handle);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Prozess in den Auftrag; false, wenn das nicht geht (der Prozess läuft trotzdem).</summary>
    public bool Add(Process process)
    {
        try
        {
            return _handle != 0 && AssignProcessToJobObject(_handle, process.Handle);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Schließt den Auftrag — noch laufende Prozesse darin enden.</summary>
    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, 0);
        if (handle != 0)
        {
            CloseHandle(handle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

#pragma warning disable SYSLIB1054 // LibraryImport bräuchte Quellgenerator-Marshalling; diese Aufrufe sind einfach.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObject(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(nint job, int infoClass, nint info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);
#pragma warning restore SYSLIB1054
}
