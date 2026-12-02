namespace Lumora.Imaging.Tests;

/// <summary>
/// Klassen, die allein laufen (nach allen übrigen, nacheinander): die Hugin-Tests starten viele Prozesse (Hilfsprozess, Ersatz-Programme,
/// mit <c>LUMORA_HUGIN_DIR</c> die echten Hugin-Werkzeuge), und zeitkritische Tests (Absturz und Abbrechen des Hilfsprozesses mit
/// Fristen von 0,3–1 s, Serien-Erkennung mit 1 s Erreichbarkeits-Grenze des Bibliotheks-Ordners) kippten parallel zu den rechenstarken
/// Klassen gelegentlich (0.5.58; einzeln immer grün).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SoloTestCollection
{
    public const string Name = "allein";
}
