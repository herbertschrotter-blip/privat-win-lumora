using Lumora.Domain.Enums;

namespace Lumora.Services.Messaging;

/// <summary>
/// Ein zusammengefügtes Ergebnis wurde gespeichert (ADR-0078): Galerie (Ergebnis-Marke), Lightbox und später die Serien
/// (abgeleiteter Zustand „zusammengefügt“) laden nach. Rückgängig meldet sich wie jeder Datei-Vorgang über
/// <see cref="FilesChangedMessage"/>.
/// </summary>
public sealed record MergeSavedMessage(int LibraryId, int ResultFileId, IReadOnlyList<int> SourceFileIds, MergeMethod Method, int BatchId);

/// <summary>
/// Ein von der Serien-Erkennung falsch zugeordnetes eigenes Ergebnis wurde gelöst (ADR-0078 Nachtrag 0.5.53 Nr. 11, Stufe 3 Teil B): Ergebnis-Marke
/// weg, Serie wieder offen — Galerie und Lightbox laden nach.
/// </summary>
public sealed record MergeResultDetachedMessage(int ResultFileId);
