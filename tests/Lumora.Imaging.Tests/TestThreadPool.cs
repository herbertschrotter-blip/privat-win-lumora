using System.Runtime.CompilerServices;

namespace Lumora.Imaging.Tests;

/// <summary>
/// Mehr Threads im Pool von Anfang an: viele Klassen laufen parallel und warten auf Hilfsprozesse — der Pool wächst sonst nur langsam, und
/// Zeitgrenzen, die über <c>Task.Run</c> messen (Erreichbarkeit des Bibliotheks-Ordners mit 1 s, Abbruch nach 300 ms), kippten unter der
/// Last (0.5.58: die Serien-Erkennung hielt den lokalen Testordner für offline).
/// </summary>
internal static class TestThreadPool
{
#pragma warning disable CA2255 // Testprojekt: gilt nur für diesen Testlauf
    [ModuleInitializer]
    internal static void Widen()
    {
        ThreadPool.GetMinThreads(out var worker, out var io);
        ThreadPool.SetMinThreads(Math.Max(worker, 64), Math.Max(io, 64));
    }
#pragma warning restore CA2255
}
