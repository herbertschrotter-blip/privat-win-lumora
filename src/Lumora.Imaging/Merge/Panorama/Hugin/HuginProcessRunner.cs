using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lumora.Imaging.Merge.Panorama.Hugin;

/// <summary>Ein Aufruf eines Hugin-Werkzeugs.</summary>
/// <param name="Tool">Name ohne Endung („cpfind“).</param>
/// <param name="Arguments">Argumente (Pfade nur relativ zum Arbeitsordner bzw. werkzeugtauglich, siehe <see cref="HuginPaths"/>).</param>
/// <param name="WorkingDirectory">Arbeitsordner (im Temp-Ordner des Katalogs), zugleich TEMP/TMP des Prozesses.</param>
/// <param name="Timeout">Höchstdauer; danach wird der Prozessbaum beendet.</param>
/// <param name="OnOutput">Jede Zeile der Standardausgabe (Fortschritt), von einem Hintergrund-Thread.</param>
/// <param name="AnyExitCode">Jeder Rückgabewert ist ein Ergebnis (<c>checkpto</c> meldet so die Zahl getrennter Bildgruppen).</param>
public sealed record HuginRun(string Tool, IReadOnlyList<string> Arguments, string WorkingDirectory, TimeSpan Timeout, Action<string>? OnOutput = null, bool AnyExitCode = false);

/// <summary>Ergebnis eines Aufrufs: Standardausgabe (gekürzt auf 1 MB). Die Fehlerausgabe geht nur ins Protokoll auf Debug-Ebene.</summary>
public sealed record HuginRunResult(int ExitCode, string Output);

/// <summary>Ein Hugin-Werkzeug ist gescheitert (Text ohne Pfade).</summary>
public sealed class HuginToolException(string tool, string message, bool timedOut = false, Exception? inner = null) : Exception(message, inner)
{
    public string Tool { get; } = tool;

    public bool TimedOut { get; } = timedOut;
}

/// <summary>
/// Steuerung der Hugin-Prozesse eines Laufs: Threads (<c>OMP_NUM_THREADS</c>, <c>--ncores</c>) und niedrige Priorität bei „nebenbei“ bzw.
/// nach „Im Hintergrund weiterrechnen“ — wirkt sofort auf den laufenden Prozess und auf alle folgenden.
/// </summary>
public sealed class HuginJobControl(int threads, bool lowPriority)
{
    private readonly Lock _lock = new();
    private Process? _current;

    public int Threads { get; private set; } = Math.Max(1, threads);

    public bool LowPriority { get; private set; } = lowPriority;

    /// <summary>Threads und Priorität neu (auch für den laufenden Prozess): weniger als alle Kerne = nebenbei, niedrige Priorität.</summary>
    public void SetThreads(int threads)
    {
        lock (_lock)
        {
            Threads = Math.Max(1, threads);
            var low = Threads < Environment.ProcessorCount;
            var changed = low != LowPriority;
            LowPriority = low;
            if (changed || low)
            {
                Apply(_current, force: true);
            }
        }
    }

    /// <summary>Nebenbei mit der übergebenen Zahl Threads, niedrige Priorität (auch für den laufenden Prozess).</summary>
    public void SetBackground(int threads)
    {
        lock (_lock)
        {
            Threads = Math.Max(1, threads);
            LowPriority = true;
            Apply(_current, force: true);
        }
    }

    internal void Attach(Process process)
    {
        lock (_lock)
        {
            _current = process;
            Apply(process);
        }
    }

    internal void Detach(Process process)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_current, process))
            {
                _current = null;
            }
        }
    }

    private void Apply(Process? process, bool force = false)
    {
        if (process is null || (!LowPriority && !force))
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.PriorityClass = LowPriority ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Normal;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // schon beendet
        }
    }
}

/// <summary>Startet Hugin-Werkzeuge als eigene Prozesse (hinter einer Schnittstelle: Tests ersetzen die Programme).</summary>
public interface IHuginProcessRunner
{
    Task<HuginRunResult> RunAsync(HuginRun run, HuginJobControl control, CancellationToken ct);
}

/// <summary>
/// Hugin-Werkzeuge als eigene Prozesse (GPL, nicht eingebunden; ADR-0078 Abnahme Nr. 2): ohne Fenster, Arbeitsordner und TEMP/TMP im
/// Temp-Ordner des Katalogs (versteckte Sitzung: im Container), Laufzeit-Bibliotheken des Pakets im Suchpfad, Threads über
/// <c>OMP_NUM_THREADS</c>, niedrige Priorität nach <see cref="HuginJobControl"/>. Jeder Aufruf läuft in einem eigenen Windows-Auftrag
/// (<see cref="HuginProcessJob"/>: kein Fehlerbericht bei einem Absturz); Abbrechen und Zeitgrenze beenden den ganzen Prozessbaum.
/// Die Fehlerausgabe (kann Pfade enthalten) geht nur auf Debug ins Protokoll.
/// </summary>
public sealed class HuginProcessRunner(string binDirectory, string? runtimeDirectory, ILogger? logger = null) : IHuginProcessRunner
{
    private const int MaxOutput = 1 << 20;
    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    public string BinDirectory { get; } = binDirectory;

    public async Task<HuginRunResult> RunAsync(HuginRun run, HuginJobControl control, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(control);
        ct.ThrowIfCancellationRequested();
        var exe = Path.Combine(BinDirectory, run.Tool + ".exe");
        if (!File.Exists(exe))
        {
            throw new HuginToolException(run.Tool, $"Hugin-Werkzeug „{run.Tool}“ fehlt — Hugin unter Einstellungen › Modelle & Daten neu laden.");
        }

        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            WorkingDirectory = run.WorkingDirectory,
            StandardOutputEncoding = Encoding.Latin1,
            StandardErrorEncoding = Encoding.Latin1,
        };
        foreach (var argument in run.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        // nichts außerhalb des Katalogs: Temp im Arbeitsordner; Threads; Laufzeit-Bibliotheken des Pakets vor dem übrigen Suchpfad
        info.Environment["TEMP"] = run.WorkingDirectory;
        info.Environment["TMP"] = run.WorkingDirectory;
        info.Environment["OMP_NUM_THREADS"] = control.Threads.ToString(CultureInfo.InvariantCulture);
        var path = info.Environment.TryGetValue("PATH", out var p) ? p : Environment.GetEnvironmentVariable("PATH");
        info.Environment["PATH"] = string.Join(';', new[] { runtimeDirectory, BinDirectory, path }.Where(x => !string.IsNullOrEmpty(x)));

        var clock = Stopwatch.StartNew();
        Process process;
        try
        {
            process = HuginProcessJob.StartWithoutErrorReports(info) ?? throw new HuginToolException(run.Tool, $"Hugin-Werkzeug „{run.Tool}“ ließ sich nicht starten.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new HuginToolException(run.Tool, $"Hugin-Werkzeug „{run.Tool}“ ließ sich nicht starten.", inner: ex);
        }

        // Windows-Auftrag: Ende des Aufrufs bzw. Abbrechen beendet alle Prozesse darin (Fehlerberichte verhindert schon die geerbte Fehlerbehandlung)
        using var job = HuginProcessJob.TryCreate();
        job?.Add(process);
        using (process)
        {
            control.Attach(process);
            try
            {
                process.StandardInput.Close(); // kein Werkzeug wartet auf Eingaben
                var output = new StringBuilder();
                var errors = new StringBuilder();
                var reading = Task.Run(async () =>
                {
                    while (await process.StandardOutput.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
                    {
                        lock (output)
                        {
                            if (output.Length < MaxOutput)
                            {
                                output.AppendLine(line);
                            }
                        }

                        try
                        {
                            run.OnOutput?.Invoke(line);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            _logger.LogDebug(ex, "Hugin: Fortschritt nicht zugestellt");
                        }
                    }
                }, CancellationToken.None);
                var draining = Task.Run(async () =>
                {
                    while (await process.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
                    {
                        lock (errors)
                        {
                            if (errors.Length < MaxOutput)
                            {
                                errors.AppendLine(line);
                            }
                        }
                    }
                }, CancellationToken.None);

                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(run.Timeout);
                try
                {
                    await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Kill(process, run.Tool, ct.IsCancellationRequested ? "Abbrechen" : "Zeitgrenze");
                    ct.ThrowIfCancellationRequested();
                    throw new HuginToolException(run.Tool, $"Hugin-Werkzeug „{run.Tool}“ hat zu lange gebraucht und wurde beendet.", timedOut: true);
                }

                try
                {
                    await Task.WhenAll(reading, draining).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // ein Kindprozess hält die Ausgabe offen: mit dem Gelesenen weiter (der Auftrag beendet ihn am Ende des Aufrufs)
                    _logger.LogDebug("Hugin: Ausgabe von {Tool} nach dem Ende nicht geschlossen", run.Tool);
                }

                var errorText = Snapshot(errors);
                if (errorText.Length > 0)
                {
                    _logger.LogDebug("Hugin: {Tool} meldet: {Errors}", run.Tool, errorText);
                }

                if (process.ExitCode != 0 && !run.AnyExitCode)
                {
                    _logger.LogWarning("Hugin: {Tool} endete mit Code {Code}", run.Tool, process.ExitCode);
                    throw new HuginToolException(run.Tool, $"Hugin-Werkzeug „{run.Tool}“ ist gescheitert (Code {process.ExitCode}).");
                }

                _logger.LogDebug("Hugin: {Tool} fertig in {Ms} ms", run.Tool, clock.ElapsedMilliseconds);
                return new HuginRunResult(process.ExitCode, Snapshot(output));
            }
            finally
            {
                control.Detach(process);
                if (!HasExited(process))
                {
                    Kill(process, run.Tool, "Ende des Aufrufs");
                }
            }
        }
    }

    private void Kill(Process process, string tool, string reason)
    {
        try
        {
            if (!process.HasExited)
            {
                _logger.LogInformation("Hugin: {Tool} wird beendet ({Reason})", tool, reason);
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // schon beendet
        }
    }

    private static string Snapshot(StringBuilder text)
    {
        lock (text)
        {
            return text.ToString();
        }
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }
}
