# ADR-0078: Serien und Zusammenfügen — aus mehreren Fotos eines, Serien still erkannt, Ergebnis als neue verknüpfte Datei

- **Status:** Accepted (Herbert, 2026-11-18, mit Mockup 28; seine Entscheidungen zu den offenen Punkten und zum Nachtrag
  0.5.44 stehen im Abschnitt „Abnahme 2026-11-18“ am Ende und gehen dem Text darüber und dem Mockup vor); Stufe 2 abgenommen
  2026-11-26
- **Datum:** 2026-11-17
- **Entscheider:** Herbert Schrotter (Wünsche, Namen „Serien“ und „Zusammenfügen …“, Projekt `Lumora.Imaging`, Reihenfolge der Verfahren;
  Zeit und Ort von der ersten Quelle mit Angabe samt GPS-Höhe, Punkt 10; Gespräch 2026-11-17), Claude (Konzept: zwei unabhängige Entwürfe bewertet und zu diesem zusammengeführt, Detailentscheidungen
  ohne Rückfrage, begründet unten)
- **Bezogen auf:** [ADR-0071](0071-foto-verbessern.md) (Fassungen, `CreateVariantsAsync`, Hochskalieren),
  [ADR-0074](0074-hintergrund-planer.md) (Datei-Spur, `IForegroundWork`, `ForegroundHold`, `BackgroundCpu`; Nachtrag 0.5.40
  „Vorschaubilder auf Vorrat“ mit `BackgroundJob.ThumbnailStock` und `IBackgroundPlanner.HasWaitingAhead` — beim Schreiben
  dieses ADR parallel entstanden, seit 0.5.40 auf main),
  [ADR-0077](0077-onedrive-bibliothek.md) (OneDrive-Bibliothek: `CloudFiles`, Shell-Vorschaubilder, vorläufiges Datum; 0.5.41),
  [ADR-0054](0054-alben-verknuepfen-statt-kopieren.md) (Alben, `FileLinkUndo`), [ADR-0067](0067-aktivitaets-anzeige.md)
  (Aktivitäts-Anzeige), [ADR-0068](0068-galerie-ordnerleiste-titelbild-kontextmenue.md) (gemeinsames Foto-Menü),
  [ADR-0049](0049-versteckte-bibliotheken.md) (versteckte Sitzung), [ADR-0035](0035-gesichtserkennung-buffalo-l-directml.md)/
  [ADR-0036](0036-gesichter-lernen-und-gruppieren.md) (Gesichter), [ADR-0048](0048-bibliotheks-trennung-und-verknuepfen.md)
  (Bibliotheks-Trennung), [ADR-0041](0041-galerie-filter-unabhaengig-kombinierbar.md) (Galerie-Filter),
  [ADR-0057](0057-foto-guete-und-highlights.md) (Foto-Güte, Wort „Serie“ in den Highlights),
  [ADR-0062](0062-ungenaue-orte-und-gps-spuren.md) (Ortsgenauigkeit), [ADR-0073](0073-app-verbindung.md) (App-Verbindung,
  Gipfelbuch), [ADR-0070](0070-modelle-und-daten.md)
  (Modelle & Daten), [ADR-0012](0012-operation-logging.md) (Protokoll), [ADR-0069](0069-katalog-sicherung-und-portabler-modus.md)
  (Sicherung vor Migrationen), [Spike 19](../spikes/19-onedrive-platzhalter.md) (OneDrive-Platzhalter), [Spike 20](../spikes/20-panorama.md) (Panorama, gelb;
  Folgen im Nachtrag am Ende)
- **Mockup:** `mockups/28-serien-zusammenfuegen.html` (abgenommen 2026-11-18 mit den Abweichungen aus „Abnahme 2026-11-18“;
  17 Ansichten, siehe Punkt 21)

## Kontext

Herbert hat viele Aufnahmen, aus denen **ein** Bild werden soll: 110 Panorama-Ordner einer DJI-Drohne (48 × 26 Bilder ≈ 360°,
43 × 21 ≈ 180°, 6 × 9 Weitwinkel 3 × 3, 3 × 3 vertikal, 10 mit anderer Bildzahl), Handy-Schwenks, Belichtungsreihen,
Serienbilder. Bisher setzt er Panoramen in Photoshop bzw. Lightroom zusammen (Drohne bis 143 MP, zugeschnitten auf ≈ 5 : 1
statt 2 : 1; Handy bis 111 MP). Lumora kann bisher nur **ein** Foto verbessern (ADR-0071, Beziehung 1 : 1).

Vorgaben: Einzelbilder bleiben Byte für Byte gleich, das Ergebnis ist eine neue Datei mit Rückgängig; Vorschau vor dem Speichern;
Vorrang, solange Herbert wartet; die versteckte Bibliothek funktioniert gleich und hinterlässt nichts außerhalb des Containers;
OneDrive-Platzhalter werden nie still heruntergeladen (Spike 19); Bibliotheken mit 50 000–500 000 Dateien; keine WPF-Referenz in
Domain/Data/Services; das Repo ist öffentlich (keine Dateinamen, Pfade oder Inhalte von Herberts Fotos, nur Zahlen).

**Probe-Lauf zu Spike 20** (Zahlen aus `werkzeuge\runs\panorama-spike`, außerhalb des Repos):

- Die DNG-Dateien der Drohne tragen die Gimbal-Winkel im XMP (`drone-dji:GimbalYaw/Pitch/Roll`, `FlightYaw`): Gier in
  ≈ 45°-Schritten, Neigung +13°/−17°/−47°/−75°. 26 Bilder = 8 Richtungen × 3 Reihen + 2 steil nach unten, aufgenommen in 51 s.
- XMP-Datum und XMP-Kameramodell weichen vom EXIF ab → Zeit und Kamera gelten nur aus EXIF.
- Der eingebaute DNG-Decoder von Windows liefert nur die eingebettete Vorschau 960 × 640. Die Raw-Bilderweiterung (WIC
  „Microsoft Raw Image Decoder“) liefert die volle Auflösung 5 472 × 3 648 in 2,3 s bei 343 MB Spitze — laut Spike 20 aber
  nativ nur 8 bit (`24bppRGB`, 16 bit nur hochgerechnet), siehe Nachtrag.
- In Handy-Serien wechselt die EXIF-Ausrichtung innerhalb einer Serie (1/3/6).
- OpenCvSharp 4.13 bindet vom OpenCV-Detail-Modul nur die Merkmale (`computeImageFeatures`) und `BestOf2NearestMatcher` an.
  Der Spike baut deshalb Startwerte, Bündelausgleich, Wellenkorrektur, Projektion, Belichtungsausgleich, Graph-Cut-Naht und
  Mehrband-Überblendung nach dem Muster `stitching_detailed` in C# nach.
- **Spike 20 liegt vor** ([`docs/spikes/20-panorama.md`](../spikes/20-panorama.md), gelb): Bildvergleich gegen Herberts
  Photoshop-Ergebnisse, Laufzeit, Speicherspitze. Die Folgen für Werkzeug, RAW und Hochskalieren stehen als Vorschlag im
  Nachtrag am Ende; bis zur Abnahme gilt Punkt 3 unverändert.

**Zwei Entwürfe** wurden unabhängig erstellt und hier zusammengeführt:

| | A „Vorschlag zuerst“ | B „Werkzeug zuerst“ |
|---|---|---|
| Bedienung | ein Fenster (Verfahren links, Vorschau Mitte, Optionen rechts); Serien prominent: Marke, Chip, Serien-Ansicht mit Aufklappen, Serien-Leiste | Assistent mit zwei Seiten („Was soll entstehen?“ → Vorschau); Serien nur als leichte Marke und Filter |
| Vollständigkeit | alle Wünsche, ausführliche Erkennung, Korrigieren von Serien, abgeleiteter Zustand „zusammengefügt“ | alle Verfahren; Serien knapper; gute Einzelideen (Ordnergrenze, Teil-Serie, Stapel je Ergebnis ein Batch, „Mehr Details“) |
| Aufwand | höher (Aufklappen in der Galerie, Probe-Vorschauen) | geringer in der Galerie, eine Seite mehr im Fenster |
| Risiko | Aufklappen in der virtualisierten Galerie (Automation-Blätter, Seiten) | Annahme „Gimbal-XMP fehlt“ durch den Probe-Lauf widerlegt; gespeicherter Zustand „zusammengefügt“ muss bei Rückgängig zurückgesetzt werden |

Rückgrat ist **Entwurf A** (vollständiger gegen die Wunschliste, Herbert will den Ein-Klick-Weg aus einer Serie, Fakten passen
zum Probe-Lauf). Aus Entwurf B kommen: Serien nie über einen Ordner hinaus mit Ordner-Signatur, Marke nur auf dem ersten Foto,
„eine Kachel je Serie“ statt Aufklappen, Platzhalter zählen mit Katalogdaten, Hinweise zu Teil-Serie und mehreren Serien,
Zeit-Nachbarn aus der Lightbox, Stapel mit einem Batch je Ergebnis, „Mehr Details aus der Serie“, zweiphasige
Panorama-Schnittstelle, Aktionsleisten-Knopf, die Fertig-Ansicht, Grenzen je Verfahren und mehrere Risiken.

## Entscheidung

### 1. Namen

- **„Serien“** heißt, was Lumora erkennt: Galerie-Filter „Serien“, Kachel-Marke „Serie · n Fotos“, Serien-Leiste.
- **„Zusammenfügen …“** heißt die Aktion: Rechtsklick-Eintrag, Aktionsleiste, Fenster „Zusammenfügen“. In Menü,
  Aktionsleiste und Knöpfen steht sie wie alle Einträge des Foto-Menüs **ohne Leerzeichen vor den drei Punkten**
  („Zusammenfügen…“, „5 Fotos zusammenfügen…“ neben „5 Fotos verbessern…“). Das gilt für alle Oberflächentexte dieses ADR
  und von Mockup 28 („Neu berechnen…“, „Danach verbessern…“); bei der Abnahme zu bestätigen (Offene Punkte).
- Das Ergebnis heißt nach seinem Verfahren („Panorama“, „Belichtungsreihe“ …) und trägt die Kennzeichnung
  „aus n Fotos zusammengefügt“.
- Code: Projekt `Lumora.Imaging`, Namespaces `Lumora.Imaging.Series` (Erkennung) und `Lumora.Imaging.Merge` (Verfahren),
  Registrierung `AddImaging()` in `ImagingServiceCollectionExtensions.cs`.
- Die Highlight-Auswahl (ADR-0057) nutzt „Serie“ bisher für ähnliche Fotos ≤ 60 s („beste aus einer Serie von n“). Das bleibt
  intern, bis die Highlights `PhotoSeries` nutzen (Ausblick, Punkt 20); danach gilt nur noch die neue Bedeutung.

### 2. Projekt und Schichten

- **`src/Lumora.Imaging`** (net10.0, ohne `UseWPF`) referenziert `Lumora.Services` (damit Data und Domain) und steht wie
  `Lumora.AppConnect` neben den Services: Domain ← Data ← Services ← Imaging ← Wpf. Services und seine Tests
  (`tests/Lumora.Tests`) bleiben frei von nativem OpenCV; die Imaging-Tests bekommen ein eigenes Testprojekt (Punkt 18).
- **Pakete** `OpenCvSharp4` + `OpenCvSharp4.runtime.win` in `Directory.Packages.props` (Apache-2.0; native
  `OpenCvSharpExtern.dll` ≈ 69 MB, nur x64/x86, kein ARM64). Version aus Spike 20 (der Spike nutzt 4.13.0.20261107).
- **Registrierung:** `services.AddImaging()` ruft `AddSeries()` und `AddMerge()`; eine Zeile in `App.xaml.cs`, weil Services
  Imaging nicht kennt. Die Oberfläche registriert sich über `AddMergeUi()` in `Wpf/Merge/MergeUiServiceCollectionExtensions.cs`.
- **Kein OpenCV-Typ in Schnittstellen:** `PixelBuffer` (Breite, Höhe, Kanäle, 8/16 bit, Stride, gepoolter Speicher).
- **Lesen und Schreiben über WIC** (lebt im Wpf-Projekt): Verträge `IImagePixelReader` und `IMergeResultWriter` in Imaging,
  Umsetzungen `WicImagePixelReader` und `WicMergeResultWriter` in `Wpf/Merge/`. Der Leser liest JPEG, HEIC, PNG, TIFF und
  DNG/RAW, wendet die EXIF-Ausrichtung an, verkleinert schon beim Dekodieren und meldet „RAW nur als eingebettete Vorschau“.
- **`OpenCvRuntime`:** prüft beim Start, ob die native DLL lädt (sonst ist das Merkmal aus, mit Hinweis — der Rest der App
  läuft weiter); schaltet OpenCL ab (`Cv2.SetUseOpenCL(false)`, `OPENCV_OPENCL_CACHE_ENABLE=0`, sonst entsteht ein
  Kernel-Cache außerhalb des Containers); vergibt die Threads zentral (Vordergrund alle Kerne, Hintergrund
  `BackgroundCpu.MaxThreads`), weil `Cv2.SetNumThreads` global wirkt; lässt höchstens einen schweren OpenCV-Lauf zur Zeit zu.
  `OpenCVException` wird je Lauf gefangen und als Fehler des Vorgangs gemeldet.
- CLAUDE.md (Schichten-Zeile und Skill-Profil, Check `imaging`, Punkt 18) und PLAN Kap. 3 werden mit Stufe 1 nachgezogen.

### 3. Panorama-Werkzeug: Schnittstelle jetzt, Umsetzung nach Spike 20

- **`IPanoramaStitcher`** in zwei Phasen:
  - `EstimateAsync(sources, PanoramaSettings) → PanoramaAlignment`: Merkmale, Paarabgleich, Startwerte (aus den Gimbal-Winkeln,
    wenn vorhanden), Bündelausgleich, Wellenkorrektur (Horizont). Das Ergebnis (Kameraparameter) steht im Rezept.
  - `ComposeAsync(alignment, ComposeSettings{Projection, Scale, Crop, ExposureComp, Seams, Bands}) → PixelBuffer`:
    Projektion, Belichtungsausgleich, Nahtsuche, Mehrband-Überblendung.
  - Vorschau, Umschalten der Aufnahmeart und volle Auflösung rufen nur `ComposeAsync` neu auf; ausgerichtet wird einmal.
- **Kandidaten** (gewählt wird im Nachtrag nach dem Bericht):
  1. **Eigene Kette auf OpenCV-Bausteinen in C#** (Merkmale/Abgleich aus OpenCV, Rest wie im Spike) — Vorzug, wenn Spike 20
     die Qualität gegen Photoshop bestätigt: volle Kontrolle über Aufnahmeart, absolute Lage für 2 : 1 und Gimbal-Startwerte.
  2. OpenCV-`Stitcher` der Hochstufe (Modus Panorama = Kugel, Scans = affin) — nur Rückfall: keine Wahl der Projektion,
     keine Kameraparameter.
  3. **Hugin** (cpfind, autooptimiser, nona, enblend) als externes, vom Benutzer installiertes Werkzeug über einen
     Prozess-Aufruf — nur, wenn die eigene Kette bei Kugel/Parallaxe deutlich schlechter ist (Punkt „Alternativen“).
  4. Eigener nativer Baustein über das OpenCV-Detail-Modul (C++-Build-Kette) — nur, wenn die eigene Kette zu langsam ist.
- Bis zum Bericht baut keine Stufe etwas, das nur zu einem Kandidaten passt.

### 4. Serien-Erkennung (`Lumora.Imaging.Series`)

- **Still im Hintergrund-Planer (ADR-0074):** neue Aufgabe `BackgroundJob.Series` („Serien“) in der Datei-Spur mit
  **Vorrang 3**, also nach Datum/Orte (0), Doppelten (1) und Foto-Güte (2). Dahinter rücken `Checksums` auf **4** und
  `ThumbnailStock` („Vorschaubilder auf Vorrat“, Nachtrag 0.5.40 zu ADR-0074, dort noch Vorrang 4) auf **5**. Serien lesen nur
  Dateiköpfe der Kandidaten (KB je Datei); Prüfsummen und Vorrat lesen ganze Dateien über Stunden. Pause, „Alle pausieren“,
  Einlesen, Katalog-Umzug und Vordergrund-Vorrang gelten wie für jede Aufgabe; nach jedem Ordner fragt die Erkennung
  `IBackgroundPlanner.HasWaitingAhead(BackgroundJob.Series)` und gibt die Spur ab, wenn Datum/Orte, Doppelte oder Foto-Güte
  warten. Die Bildprüfung (Stufe C) holt nur die Erlaubnis (`CanRun`) und rechnet einzeln mit niedriger Thread-Priorität.
- **„Niedriger Vorrang“ (Herberts Wunsch):** Gegenüber allem, worauf Herbert wartet, hat die Erkennung den niedrigsten Rang —
  sie pausiert bei jedem `IForegroundWork`, läuft mit niedriger Thread-Priorität und höchstens `BackgroundCpu.MaxThreads`.
  Innerhalb der Hintergrund-Aufgaben steht sie bewusst vor Prüfsummen und Vorrat (Begründung unten); das weicht vom Wortlaut
  ab und ist bei der Abnahme zu bestätigen (Offene Punkte). Rückfall bei „nein“: Vorrang 5 hinter den Prüfsummen, dann sieht
  Herbert Serien in einer großen Bibliothek erst nach deren Erstlauf.
- **Eine Serie bleibt in einem Ordner.** Arbeitseinheit ist ein Ordner mit geänderter Signatur (`SeriesFolderScans`: Anzahl,
  größte FileId, jüngste Änderungszeit, Erkenner-Version), höchstens 500 Dateien je Stapel. Der erste Lauf geht einmal über alle
  Ordner, danach nur über geänderte (`FilesChangedMessage`). Was über Ordner hinweg gehört, geht über die freie Auswahl.
- **Stufe A — Katalog** (auch für Platzhalter): Videos, Archiv-Einträge, Ergebnisse (`MergedPhotos`) und Fassungen
  (`PhotoVariants`) bleiben draußen. Nach Aufnahmezeit sortiert, gleiche Kamera (EXIF-Hersteller/-Modell, nie XMP):
  - **enger Lauf:** Lücke ≤ max(3 s; 2,5 × Median-Lücke des Laufs) und ≤ 15 s, höchstens 10 min, mindestens 3 Fotos;
  - **Intervall:** mindestens 20 Fotos mit gleichmäßigem Abstand (1 s–10 min, Streuung ≤ 10 %);
  - **DJI-Panorama-Ordner** (Name `^\d{3}_\d{4}$`, Hersteller DJI) sind immer Kandidat.
- **Stufe B — Dateikopf**, nur Kandidaten, nur lokale Dateien: `IFileMetadataProbe` liefert aus demselben Öffnen zusätzlich
  `CaptureDetails` (Belichtungszeit, Blende, ISO, Belichtungskorrektur, `ExposureMode`, Brennweite KB, Fokusabstand, SubSec,
  Gimbal-Gier/-Neigung/-Rollen, Flug-Gier). Sie landen in `FileCaptureDetails` (gültig für Größe/Änderungszeit). Neue Dateien
  bekommen die Angaben beim ohnehin laufenden Datums-/Orte-Durchgang aus dem Gedächtnis des Probes.
- **Stufe C — Bildprüfung**, nur für unsichere Handserien ohne Gimbal: ORB-Abgleich benachbarter Vorschaubilder (400 px aus dem
  Cache `{fileId}_400_still.jpg`, nie die Originale) → Überlappung und Bewegung (Schwenk, Stand, Zoom). Genau diese
  Vorschaubilder legt der Vorrat (Nachtrag 0.5.40) nach und nach an. Fehlt eines, wartet die Erkennung nicht auf den Vorrat (er
  steht dahinter), sondern erzeugt es für diese wenigen Kandidaten selbst über `IThumbnailService.CreateStockAsync` — gleicher
  Renderer, gleiche Cache-Datei, gleicher DB-Status, nur lokale Dateien, nie ein Download. Platzhalter bleiben ohne Stufe C
  (Punkt 14).
- **Arten und Regeln** (`SeriesClassifier`, rein; Gründe als Codes, Texte erst in der Oberfläche):

  | Art | Erkannt an | Vorschlag |
  |---|---|---|
  | Panorama | DJI-Ordner + Gimbal (Sicherheit 0,95); DJI-Ordner ohne Gimbal nach Bildzahl (0,8); Handserie mit Überlappung 15–70 % bei vorwiegend seitlicher oder senkrechter Bewegung (0,6–0,8) | Panorama, Aufnahmeart nach Punkt 6 |
  | Belichtungsreihe | `ExposureMode` = 2 (automatische Reihe) oder Stufen ≥ 0,7 EV (EV aus Blende, Zeit, ISO bzw. Belichtungskorrektur) bei gleicher Brennweite, Lücke ≤ 2 s | Belichtungsreihe (HDR) |
  | Serienbild | ≥ 3 Fotos, Lücke ≤ 2 s (SubSec), gleiche Einstellungen | Entrauschen bei ISO ≥ 800; sonst Leute entfernen ab 5 Fotos über ≥ 10 s; daneben Langzeit; ab ≥ 2 Gesichtern je Foto Bestes Gruppenfoto |
  | Fokusreihe | wandernder Fokusabstand bei gleicher Belichtung (nur wo EXIF bzw. Hersteller ihn liefern) | Fokus-Stapel; ohne Angabe nur über freie Auswahl |
  | Intervall | Regel „Intervall“ aus Stufe A | Zeitraffer |
  | Panorama-Belichtungsreihe | wiederkehrende Gimbal-Stellungen mit Zyklus aus 3 oder 5 Belichtungen | HDR-Panorama |

- **Sicherheit:** unter 0,5 wird nichts gespeichert; 0,5–0,7 gespeichert, aber nur im Fenster als Vorschlag gezeigt; ab 0,7
  Marke, Filter und Ein-Klick-Knopf.
- **Abgleich** (`SeriesReconciler`): ≥ 50 % gemeinsame Fotos (bezogen auf die kleinere Serie) = dieselbe Serie; der
  Benutzerzustand bleibt (gesehen, verworfen, hinzugefügte und ausgenommene Fotos).
- **Zustand:** Neu → Gesehen (beim ersten Öffnen) → Verworfen („Keine Serie“, auf Wunsch wieder herstellbar).
  **„Zusammengefügt“ wird nicht gespeichert, sondern abgeleitet** (ein Ergebnis mit dieser `SeriesId` oder alle Quellen in
  `MergedPhotoSources`). Rückgängig muss dadurch keinen Zustand zurücksetzen.
- **Vorhandene Ergebnisse erkennen** (Stufe 2): Eine breite Datei derselben Kamera (Seitenverhältnis ≥ 2 : 1 oder ≥ 1,5 × die
  Pixel eines Einzelbilds) mit Aufnahmezeit innerhalb der Serie, auch in einem anderen Ordner derselben Bibliothek, gilt als
  „schon zusammengefügt (eigene Datei)“. Sie wird als Ergebnis verknüpft (`MergedPhotos.Tools = "extern"`), die Serie wird nicht
  mehr angeboten. So zählen Herberts bisherige Photoshop/Lightroom-Panoramen mit.
- **Aktivitäts-Anzeige:** `ActivityKind.Series = 19` „Serien erkennen · 12 400 / 48 000“, nur solange es läuft; unter
  „Zuletzt fertig“ nur bei Fehlern. Keine Meldung, kein Popup — nur der Zähler „n neu“ am Chip.
- Dienste: `SeriesDetector` (rein, Stufe A), `SeriesClassifier`, `DjiPanoramaFolderRule`, `PanoramaLayoutGuesser`,
  `ThumbnailOverlapProbe`, `SeriesReconciler`, `SeriesIndexService` (Hintergrund), `ISeriesService` (`GetMarksAsync`,
  `ListAsync`, `GetAsync`, `CountNewAsync`, `MarkSeenAsync`, `DismissAsync`, `RestoreAsync`, `ExcludeItemsAsync`,
  `AddItemsAsync`), `SeriesSettingsStore` (`series.*`). Derselbe Klassifizierer bewertet im Fenster die freie Auswahl.

### 5. Die Verfahren (Mockup 28, Ansichten 5–10)

Je Verfahren eine `IMergeEngine` (`Method`, `Check(MergeInput) → Eignung + Grund`, `PreviewAsync`, `RenderAsync(recipe)`):

| Verfahren | Eingabe | Ergebnis | Optionen | Technik | Stufe |
|---|---|---|---|---|---|
| **Panorama** | 2–200 überlappende Fotos (15–70 %), möglichst eine Kamera | `_panorama.jpg` (TIFF 16 bit wahlweise bei RAW) | Aufnahmeart (Punkt 6), Zuschnitt, Belichtung ausgleichen, Quelle JPEG/RAW, Größe | Kette aus Punkt 3 | 1, 3 |
| **Belichtungsreihe (HDR)** | 2–9 Fotos einer Szene, gestufte Belichtung | `_hdr.jpg` | Stil Natürlich (Exposure Fusion) / Kräftig (HDR + Tonung), Ausrichten (aus der Hand / Stativ), Geister entfernen + Bezugsbild, Vorher/Nachher gegen die mittlere Belichtung | `MergeMertens` bzw. `CalibrateDebevec` + `MergeDebevec` + Reinhard/Mantiuk; Ausrichten über Merkmale + ECC | 4 |
| **Entrauschen / mehr Details** | 4–64 Fotos einer Szene, gleiche Belichtung | `_entrauscht.jpg` | Stärke (Ausreißer verwerfen), Bezugsbild (Standard: schärfstes), „Mehr Details aus der Serie“ 1,5× / 2× (ab 8 Fotos aus der Hand) | ausrichten, Sigma-Clipping-Mittel in Kacheln; Mehr Details = Shift-and-add auf feinerem Gitter | 4 |
| **Leute entfernen** | ab 5 (besser 10) Fotos über ≥ 10 s, gleiche Belichtung | `_ohne-leute.jpg` | Bezugsbild, Maske „veränderte Stellen“, Hinweis „jede Stelle muss meist frei sein“; später Pinsel „aus Foto n übernehmen“ | Median je Pixel über ausgerichtete Bilder, kachelweise | 4 |
| **Langzeitbelichtung** | ab 5 Fotos | `_langzeit.jpg` | Weich (Mittel: Wasser, Wolken) / Lichtspuren (Hellste), Stativ (nicht ausrichten) | Mittel bzw. Maximum | 4 |
| **Fokus-Stapel** | 3–64 Fotos mit wanderndem Fokus, gleiche Belichtung | `_fokus.jpg` | Ausrichten mit Maßstab, Glättung, Rand beschneiden, Überlagerung „Schärfe-Herkunft“, Hinweis auf Halos | Laplace-Energie → Auswahlkarte → Pyramiden-Überblendung; ECC mit Maßstab gegen das „Atmen“ des Fokus | 5 |
| **Zeitraffer** | 20–10 000 Fotos in gleichmäßigem Abstand | `_zeitraffer.mp4` (Video-Katalogzeile) | Bilder je s 24/25/30 (zeigt die Länge), 1080p / 4K, Ausschnitt 16 : 9, Ausrichten, Flimmern ausgleichen | Rohbilder per stdin an FFmpeg (keine Einzelbild-Dateien), libx264 CRF 18, sonst vorhandener Encoder; Suche wie `FfmpegVideoThumbnailer` | 5 |
| **HDR-Panorama** | Panorama-Positionen × 3 oder 5 Belichtungen | `_hdr-panorama.jpg` | Gruppen („26 Positionen × 3 Belichtungen“), HDR-Optionen, Panorama-Optionen | je Position fusionieren, dann Panorama | 5 |
| **Bestes Gruppenfoto** | 2–20 Fotos einer Gruppe, ≥ 2 Gesichter je Foto | `_gruppenfoto.jpg` | Grundbild (Standard: beste Foto-Güte, ADR-0057), je Person ein Gesicht aus der Serie | siehe unten | 6 |

- **Gemeinsame Bausteine:** `FrameAligner` (Merkmals-Homographie auf verkleinerten Bildern, Feinschliff `FindTransformECC`,
  auf volle Größe skaliert), `MergeMemoryBudget` (freier Arbeitsspeicher über `GlobalMemoryStatusEx` → höchste machbare
  Größe, Kachelgröße), `MergeRecipe` (JSON: Verfahren, Optionen, Kameraparameter, Zuschnitt, Verstärkungen — für volle
  Auflösung, „Neu berechnen“ und Stapel), `MergeLimits`, `MergeNaming`, `MergeSettingsStore` (`merge.*`).
- **Grenzen:** Stapel-Verfahren höchstens 64 Bilder und nur gleiche Bildgröße (sonst ausgegraut: „verschiedene Bildgrößen“),
  Panorama höchstens 200, Zeitraffer gestreamt bis 10 000. Videos, Archiv-Einträge und fehlende Dateien werden mit Zahl
  ausgelassen („2 Videos werden nicht verwendet“).
- **Bestes Gruppenfoto** nutzt die vorhandene Gesichtserkennung (ADR-0035/0036): Gesichter aus `Faces` (Box, Landmarken,
  Fingerabdruck); fehlende erkennt Lumora jetzt mit Vorrang (Grafikkarte). Zuordnung über die Fotos per Fingerabdruck
  (Kosinus ≥ 0,5) und Position; benannte Personen tragen ihren Namen. Vorgeschlagen wird je Person das beste Gesicht nach
  Schärfe, Gesichtsgüte und Frontalität (wie `FaceCoverScoring`); „Augen zu“ erst mit dem Landmarken-Modell 2d106det aus dem
  buffalo_l-Archiv (gleiche Quelle und Lizenz, bisher nicht entpackt) als eigener Eintrag in „Modelle & Daten“ nur nach
  Bestätigung — ohne es fehlt nur diese Marke. Getauscht wird nur das Gesicht derselben Person (lokal ausrichten +
  `SeamlessClone` mit erweiterter Ellipsen-Maske); ist die Zuordnung unsicher, wird nicht getauscht. Ohne geladene
  Gesichtserkennung ist das Verfahren ausgegraut („braucht Gesichtserkennung“). Die Gesichtserkennung liest das Ergebnis neu.

### 6. Panorama: Aufnahmearten wie in Photoshop (Mockup 28, Ansicht 5)

- **Wahl:** Automatisch (→ Vorschlag) | **Kugel 360°** (equirektangular 2 : 1, Lücken oben/unten gefüllt, GPano-XMP für
  360°-Betrachter) | **Zylinder** (bis ≈ 180° und mehr, Handy-Schwenk, DJI 21 Bilder) | **Perspektive** (wenige Bilder,
  Weitwinkel 3 × 3) | **Vertikal** (senkrechter Schwenk) | **Nur verschieben** (Scans, affin).
- **Vorschlag** (`PanoramaLayoutGuesser`, umstellbar):
  - mit Gimbal: Gier-Spanne ≥ 300° und Neigung bis ≤ −70° → Kugel 360°; Gier-Spanne 120–300° → Zylinder; Gier fest
    (< 15°) und Neigungs-Spanne ≥ 30° → Vertikal; sonst Perspektive;
  - DJI-Ordner ohne Gimbal nach Bildzahl: 26 → Kugel, 21 → Zylinder, 9 → Perspektive, 3 → Vertikal, sonst Automatisch ohne
    Ein-Klick-Vorschlag;
  - ohne Gimbal: Bildwinkel aus der Brennweite KB plus Schwenk aus der Bildprüfung (Stufe C); ohne Kamera im EXIF (Scans)
    → Nur verschieben.
- Umschalten rechnet nur die Projektion neu (Sekunden), die Ausrichtung bleibt.
- **Zuschnitt:** Gerade Kanten | Lücken füllen | Ungeschnitten. Kugel 360° steht auf „2 : 1, Lücken füllen“ (Himmel: weicher
  Verlauf aus den obersten Zeilen; Boden: Inpainting, mit dem LaMa-Modell aus „Foto verbessern“, wenn geladen), wahlweise
  „Gerade Kanten“ wie die bisherigen Photoshop-Ergebnisse (≈ 5 : 1).
- **Kette:** Merkmale auf ≈ 0,6 MP, Bündelausgleich (Strahl), Wellenkorrektur, Belichtungsausgleich (Blockverstärkung),
  Nahtsuche (Graph-Cut), Mehrband-Überblendung, volle Auflösung aus dem Rezept. EXIF-Ausrichtung wird vor dem Ausrichten
  angewandt.
- **RAW (DNG) als Quelle** über die Raw-Bilderweiterung in 16 bit (Vorschau aus den JPEG-Geschwistern bzw. kleiner dekodiert);
  fehlt die Erweiterung, Rückfall auf JPEG mit Hinweis. Wahlweise „Farben an JPEG angleichen“. *(Spike 20: die Erweiterung
  liefert nur 8 bit; Vorschlag im Nachtrag: eigene 16-bit-Entwicklung für DNG, Erweiterung nur Rückfall.)*
- **Größe:** Kugel 360° Standard 16K (16 384 × 8 192 ≈ 134 MP), sonst Vorschlag ≤ 150 MP; „Voll“ (DJI-Kugel rechnerisch
  ≈ 30 000 × 15 000 ≈ 450 MP, ein 16-bit-Puffer allein ≈ 2,7 GB) nur, wenn `MergeMemoryBudget` reicht — sonst ausgegraut mit
  Zahl; „Klein“ ≈ 40 MP. Keine Kante über 65 535 px (JPEG-Grenze).

### 7. Start-Wege (Mockup 28, Ansichten 2–4 und 16)

- **Rechtsklick** im gemeinsamen Foto-Menü. `PhotoContextMenuBuilder.Build` läuft heute an zwei Stellen: in der Galerie
  (`GalleryView.PhotoMenu.cs`, Kachel und Listenzeile, `PhotoMenuSource.Gallery`/`List`) und in der Lightbox
  (`LightboxWindow.PhotoMenu.cs`, `PhotoMenuSource.Lightbox`). Unter „Bearbeiten ▸“ direkt nach „Foto verbessern…“ bzw.
  „n Fotos verbessern…“:
  - ab 2 Fotos „n Fotos zusammenfügen…“ (Beispiel „5 Fotos zusammenfügen…“);
  - bei einem Foto einer Serie „Serie mit 26 Fotos zusammenfügen…“;
  - in Galerie, Liste und Lightbox bei einem Foto ohne Serie „Zusammenfügen…“ — das Fenster zeigt die Zeit-Nachbarn
    (gleicher Ordner, gleiche Kamera, ± 2 min) im Filmstreifen, noch nicht angehakt; Vorschau und Verfahren erst ab 2 Haken;
  - ausgegraut mit Tooltip bei Videos, Archiv-Einträgen, fehlenden Dateien, gemischten Bibliotheken oder nicht geladenem OpenCV.
  - Bei Mehrfachauswahl fallen wie bisher Öffnen, Personen, Titelbild, Suchen und Eigenschaften weg (ADR-0068).
  - `PhotoMenuHost` bekommt `Merge` (Action), `CurrentAlbumId` und `SeriesOf(FileId)`.
- **Aktionsleiste der Galerie:** „Zusammenfügen…“ ab 2 gewählten Fotos.
- **Aus einem Album:** Ein eigenes Album öffnet sich als gefilterte Galerie (Bedingung „Album …“), der Start läuft also über
  dieselben Wege; die Lightbox übernimmt `CurrentAlbumId` von der Galerie, aus der sie geöffnet wurde. Im Fuß des Fensters
  steht „auch ins Album „…““ (gesetzt); nach dem Speichern trägt `IAlbumService.AddFilesAsync(albumId, [Ergebnis])` das
  Ergebnis als Verknüpfung ein (ADR-0054). Bei intelligenten Alben gibt es keinen Haken (der Filter entscheidet).
- **Aus einer Story:** Die Story-Seite hat das gemeinsame Foto-Menü nicht (ADR-0068 nennt sie als Ort, gebaut ist dort nur
  „Als Titelbild für ▸“ über `FillCoversAsync`). Gestartet wird deshalb über die Lightbox, die sich aus der Story öffnet. Das
  Ergebnis kommt nicht von selbst in die Story (Storys wählen ihre Fotos selbst; von Hand über „Story ▸“). Das Menü in der
  Story-Seite einzubauen, gehört nicht zu diesem Vorhaben (Ausblick, Punkt 20).
- **Aus einer erkannten Serie mit einem Klick:** Knopf auf der Serien-Kachel bzw. in der Serien-Leiste → Fenster mit
  vorausgewähltem Verfahren und vorausgewählter Aufnahmeart, die Vorschau startet sofort.
- **Viele Serien auf einmal:** Stapel (Punkt 12).
- **Hinweise beim Start:** Teil einer Serie („Diese Fotos gehören zu einer Serie mit 26 Fotos — alle 26 nehmen?“), mehrere
  Serien („Die Auswahl enthält 2 Serien — getrennt zusammenfügen (2 Ergebnisse) oder als ein Bild?“).
- Kein eigenes Tastenkürzel in Stufe 1 (Strg+M ist „In die Bibliothek…“, `PhotoMenuGestures.IntoLibrary`).

### 8. Fenster „Zusammenfügen“ (Mockup 28, Ansichten 5–11)

`MergeWindow` + `MergeViewModel` (erbt von `AppFluentWindow`, nicht modal, eines je Sitzung; Dialoge nur über `IDialogService`):

- **Links die Verfahrensliste** (alle neun): je Verfahren „passt“ / „eher nicht“ mit Grund („Belichtung überall gleich“), noch
  nicht gebaute als „kommt später“. Der Vorschlag ist hervorgehoben, darüber der Kasten „Warum dieser Vorschlag“ mit den
  Belegen (DJI-Ordner, Gimbal 8 × 3 + 2, 51 s, gleiche Kamera, EV-Stufen, Überlappung).
- **Mitte die Bühne:** große Vorschau mit Zuschnitt-Rahmen und schraffierten Lücken, Zoom/Verschieben, Vorher/Nachher-Regler bei
  HDR und Stapel-Verfahren (wie `EnhanceStageOverlay`), Überlagerungen „Nähte“, „veränderte Stellen“, „Schärfe-Herkunft“,
  Fortschritt mit Schritt („Nähte suchen 4/6“).
- **Unten der Filmstreifen der Quellen:** Haken, Rolle („−2 EV“, „Reihe 2 · 45°“), Marken „nicht eingebunden“, „nur
  OneDrive“, „fehlt“.
- **Rechts die Optionen** des gewählten Verfahrens (Punkte 5 und 6), bei Panorama die Aufnahmearten als Kacheln mit Mini-Skizze.
- **Fuß:** Dateiname (`<erstes Bild>_panorama.jpg`), Ablage („neben dem ersten Einzelbild“), „auch ins Album …“, „gemeinsame
  Tags übernehmen“, Zeit- und Speicherschätzung, [Als neue Datei speichern] [Verwerfen].
- **Nach dem Speichern:** Fortschritt (Schrittliste, Restzeit, „Im Hintergrund weiterrechnen“ schließt das Fenster, Abbrechen),
  dann die **Fertig-Ansicht** (Öffnen, In der Galerie zeigen, Rückgängig, Danach verbessern…, Schließen).
- **Gestartet mit einem Foto** (Galerie, Liste oder Lightbox ohne Serie): Filmstreifen mit dem Foto (angehakt, Bezug) und den
  Zeit-Nachbarn (nicht angehakt, „Alle n anhaken“); die Verfahren stehen auf „eher nicht · nur 1 Foto angehakt“, die Bühne
  zeigt „Mindestens 2 Fotos anhaken“, Speichern ist gesperrt.
- **Analyse** in ≤ 2 s (`IMergeService.AnalyzeAsync`: Katalog, `FileCaptureDetails`, Bildprüfung auf Vorschaubildern) mit
  Warnungen über der Vorschau (verschiedene Kameras; Fotos aus verschiedenen Bibliotheken → gesperrt; Platzhalter, Punkt 14).
- **Eigene Ansichten** für Gruppenfoto (Grundbild mit nummerierten Gesichtsrahmen, darunter je Person eine Leiste mit dem
  Gesicht aus jedem Foto, Marken „Vorschlag“, „unscharf“, „abgewandt“, „Augen zu“; Klick tauscht) und Zeitraffer
  (Abspielfläche aus den Vorschaubildern mit Play/Pause und Zeitleiste, Zustand von FFmpeg).

### 9. Galerie (Mockup 28, Ansichten 1–3)

- **Kachel-Marke** „Serie · 26 Fotos“ mit Art-Symbol (Panorama, Belichtung, Stapel, Fokus, Intervall) nur auf dem **ersten**
  Foto einer Serie; die übrigen tragen einen kleinen Punkt mit Tooltip („Teil einer Serie mit 26 Fotos“).
  - Klick auf die Marke → Bedingung „Serie: Panorama · 26 Fotos“ in „Es gilt“ plus Serien-Leiste; × führt zurück.
  - Rechtsklick auf die Marke: Serie mit 26 Fotos zusammenfügen…, Fotos der Serie zeigen, Keine Serie.
  - Nach dem Zusammenfügen trägt die Marke ein Häkchen.
- **Ergebnis-Marke** „Panorama · aus 26 Fotos“: öffnet Ergebnis und Quellen in der Lightbox (Ergebnis zuerst).
- Marken werden je Seite gebündelt nachgetragen wie „2 Fassungen“; Kacheln bleiben UI-Automation-Blätter (Klick auf Marke
  und Knopf per Treffer-Test im `GalleryListBoxItem`, Aktionen zusätzlich im Kontextmenü und per Tastatur).
- **Chip „Serien · 12 neu“** in der Zeile „Inhalt“ neben „Doppelte“. Flyout:
  - Arten mit Zahlen als Haken-Liste;
  - Zustand Neu | Offen | Alle | Zusammengefügt | Verworfene;
  - „Eine Kachel je Serie“ (Standard an);
  - Stand der Erkennung („aktuell“ bzw. „läuft · 62 %“, „3 Ordner nur in OneDrive“);
  - „Alle 108 sichtbaren zusammenfügen…“ (Stapel; die Zahl folgt dem Filter).
  - In „Es gilt“: „Serien: Panoramen, offen ×“. Mit allen übrigen Filtern kombinierbar (ADR-0041); eine Serie zählt, wenn
    ihr erstes Foto den Filter erfüllt. Arten und Zustand lassen sich im intelligenten Album speichern, eine einzelne Serie nicht.
- **Eine Kachel je Serie:** Die Abfrage zeigt nur das Titelbild jeder Serie (erstes Foto, nach dem Zusammenfügen das Ergebnis)
  mit Stapel-Rand, „Panorama · Kugel 360°“, „26 Fotos · 51 s“, Marke „neu“ und beim Darüberfahren dem Ein-Klick-Knopf
  („Panorama 360° zusammenfügen“ + Pfeil für andere Verfahren). Kein Aufklappen in der Galerie: Klick oder Enter öffnet die
  Serie (Bedingung + Serien-Leiste). Tageskopf wie in der Zeitachse.
- **Serien-Leiste** über einer geöffneten Serie: Art-Symbol, Titel („Panorama · Kugel 360° · 26 Fotos“), Zeitspanne, Kamera,
  Gründe als Chips, Probe-Vorschau (Stufe 2: mittleres Foto; Stufe 3: Mini-Panorama bzw. Fusion aus den Vorschaubildern, Cache
  `thumbs\{libraryId}\series\{seriesId}_{signatur}.jpg` im Katalog-Datenordner), Knöpfe [Panorama 360° zusammenfügen ▾]
  [Alle auswählen] [Serie anpassen] [Keine Serie]. Der Pfeil bietet die übrigen passenden Verfahren mit „passt“/„eher nicht“.
  Beim Öffnen wird die Serie „gesehen“, der Zähler am Chip sinkt.
- **Serie korrigieren:** „Keine Serie“ (verworfen, bleibt über den Abgleich); „Serie anpassen“ blendet Haken ein (Foto
  herausnehmen = Origin 2); „Zur Serie hinzufügen ▸“ auf gewählten Fotos (Origin 1); Flyout „Verworfene“ mit „Wieder als Serie
  zeigen“; Einstellungen „Serien neu erkennen“ (Benutzerzustand bleibt).
- **Quellen einklappen:** Einstellung „Quellen zusammengefügter Serien in der Galerie einklappen“, Standard **an** (sonst füllen
  über 2 200 Drohnen-Einzelbilder die Galerie); Regel wie „beste Fassung zeigen“: nur, wenn das Ergebnis im Bereich bzw. im
  gefilterten Ordner liegt. Erreichbar bleiben die Quellen über die Ergebnis-Marke.
- **Suchen ▸** „Gleiche Serie“, bei einem Ergebnis „Quellen“, bei einer Quelle „Zusammengefügtes Ergebnis“ (über `ApplySearch`).
- **Abfragen:** `GalleryPageSource.Series.cs` hängt Marken-Spalten und Klauseln nur an, wenn der Bereich Serien- bzw.
  Merge-Zeilen hat (Plan-Test analog `Ordner_ohne_Verknuepfungen_behaelt_den_Abfrageplan`). `GallerySeriesFilter` in
  `GalleryFilterState` zählt in `ActiveCount`. `GalleryItem.Series.cs` (Marken), `GalleryViewModel.Series.cs` (Chip, Zähler,
  Serien-Leiste, Ein-Klick, Stapel).

### 10. Ergebnis als neue Datei, Kennzeichnung, Verknüpfung (Mockup 28, Ansichten 11 und 14)

- **Datei-Vorgang** `IFileOperationService.CreateMergedAsync(IReadOnlyList<MergeCreateRequest>)` in
  `Services/Operations/FileOperationService.Merge.cs`, `OperationType.CreateMerged = 16`. Gleicher Ablauf wie
  `CreateVariantsAsync` (ADR-0071): Zwischendatei an das Ziel verschieben, Files-Zeile, FTS, Ordnerkette, freier Name „ (2)“,
  Ziel nur unter den Wurzeln der Bibliothek der Quellen, Scan-Sperre, eigene Pfade, `ActivityScope`. Der Element-Schritt wird
  dafür in `ExecuteCreateDerivedItemAsync` herausgezogen (Rückruf für die Verknüpfung). `ActivityTrackingFileOperationService`
  reicht die Methode durch.
- **Rückgängig** = Ergebnis in den Papierkorb, Katalogzeile weg; `MergedPhotos`, `MergedPhotoSources`, Album- und
  Story-Verknüpfung gehen per Kaskade mit. Die Serie ist danach sofort wieder „offen“ (abgeleiteter Zustand).
- **Ablage:** neben dem **ersten Einzelbild** (früheste Aufnahme, Position 0), wahlweise Unterordner „zusammengefügt“; Option
  „Drohnen-Panorama-Ordner: eine Ebene höher ablegen“ (Standard aus). Nie überschreiben.
- **Alle Quellen aus einer Bibliothek** (ADR-0048); gemischte Auswahl ist gesperrt.
- **Dateinamen:** `<erstes Bild>_panorama.jpg`, `_hdr.jpg`, `_entrauscht.jpg`, `_ohne-leute.jpg`, `_langzeit.jpg`,
  `_fokus.jpg`, `_hdr-panorama.jpg`, `_gruppenfoto.jpg`, `_zeitraffer.mp4` (Zusätze einstellbar, Punkt 17).
- **Metadaten — Zeit, Ort und Höhe (Nachtrag nach Herberts Vorgabe, 2026-11-17):** Zeit und Ort des Ergebnisses müssen
  stimmen, damit Orte, Storys und die App-Verbindung es derselben Tour zuordnen wie die Einzelbilder (Gipfelbuch fragt nach
  Zeitfenster und Kartenausschnitt, `CatalogPhotoCatalog`, ADR-0073).
  - **Aufnahmezeit** (mit Quelle, Genauigkeit und Versatz) von der frühesten Quelle, **die eine Aufnahmezeit hat**; Quellen
    ohne Zeit zählen nicht. Hat keine Quelle eine, bleibt sie leer — nie das Erstelldatum der Ergebnisdatei.
  - **Ort** von der ersten Quelle, **die einen Ort hat**, nicht starr vom ersten Bild: Handys haben beim ersten Bild einer
    Serie oft noch keinen GPS-Fix. Echtes GPS (`GeoAccuracy.Exact`) geht vor geschätztem (ADR-0062), bei gleicher Güte die
    früheste Quelle. Maßgeblich sind die Katalogwerte, also zählen auch in Lumora gesetzte Orte. Lag eine Quelle bis eben
    nur in OneDrive, fehlt ihr im Katalog noch der Ort (ADR-0077: GPS erst, wenn die Datei lokal ist); dann liest das
    Zusammenfügen Ort und Zeit aus der gerade geladenen Datei selbst. Hat keine Quelle einen Ort, bleibt er leer (kein
    Raten aus Nachbarfotos); „Ort setzen…“ geht wie bei jedem Foto.
  - **Kamera** von der ersten Quelle.
  - **Katalog:** Die Files-Zeile des Ergebnisses bekommt Zeit (`CapturedAt`, `CapturedAtSource`, `CapturedAtPrecision`,
    `CapturedAtOffset`) und Ort (`Latitude`, `Longitude`, `GeoAccuracy`, `GeoAccuracyReason`) sofort beim Anlegen aus den so
    gewählten Quellen — wie `CreateVariantsAsync` sie vom Original übernimmt. Die App-Verbindung findet das Ergebnis damit
    ohne Nachlesen der Datei.
  - **Datei:** Bei JPEG-Quelle der EXIF-Block der ersten Quelle über `JpegExifCopier` (Ausrichtung 1); stammt der Ort von
    einer anderen Quelle, wird deren GPS-Block eingesetzt. Bei DNG-Quelle ein eigener EXIF-Block mit Datum, Kamera und dem
    **ganzen** GPS-Block der Ortsquelle: Breite/Länge, **Höhe** (`GPSAltitudeRef`/`GPSAltitude`, Tags 5/6) und GPS-Zeit
    (Tags 7/29). Ohne Höhe und GPS-Zeit stufte jedes Nachlesen der Datei (z. B. „Neu aufbauen“) den Ort als „geschätzt“ ein
    (`GeoAccuracyReason.NoAltitudeNoTime`); die Höhe brauchen außerdem Gipfelbuch und der geplante 3D-Übergang in Orte. Bei
    DJI gilt die EXIF-GPS-Höhe, nicht die Flughöhe über dem Startpunkt aus dem XMP (`RelativeAltitude`). Zeitraffer (MP4):
    Katalog wie oben, in der Datei Aufnahmezeit (`creation_time`) und Ort (`©xyz`).
  - **XMP:** `CreatorTool` „Lumora“, Verfahren, Quellenzahl; bei Kugel 360° GPano (`ProjectionType` equirectangular,
    `UsePanoramaViewer`, Vollbild-Maße).
  - Das Eigenschaften-Fenster nennt die Herkunft, z. B. „Datum: erstes Bild“, „Ort: Bild 3 von 26 (erstes mit Ort)“. Gleiches
    gilt für Stapel und „Neu berechnen…“.
- **Tags:** nur die gemeinsamen aller Quellen (Haken „gemeinsame Tags übernehmen“, an). **Favorit und Sterne nicht** (neues
  Bild). **Personen** ermittelt die Gesichtserkennung neu. Die Quellen melden `UsageReport.Used` (ADR-0072).
- **Kennzeichnung** „aus n Fotos zusammengefügt“: Ergebnis-Marke in der Galerie, Lightbox-Zeile „Zusammengefügt aus 26 Fotos ·
  Panorama, Kugel 360° · Quellen zeigen · Neu berechnen…“ („Neu berechnen“ öffnet das Fenster mit dem gespeicherten Rezept und
  speichert als weitere Datei), Abschnitt „Zusammengefügt“ im Eigenschaften-Fenster (Verfahren, Aufnahmeart, Größe, Quelle
  JPEG/RAW, Quellenzahl, davon nicht mehr vorhanden).
- **Warum nicht `PhotoVariants`:** Die Tabelle hat genau ein `OriginalFileId`; „beste Fassung zeigen“ würde nur die erste Quelle
  ausblenden, die Marke „2 Fassungen“ wäre falsch. Ein Ergebnis kann aber selbst Fassungen aus „Foto verbessern“ bekommen
  (`PhotoVariants` mit `OriginalFileId` = Ergebnis).

### 11. Schema und Domain

- **Migration `AddMergedPhotos`** (Stufe 1, nur CREATE TABLE):
  - `MergedPhotos (FileId PK → Files ON DELETE CASCADE, Method INT, Projection INT NULL, SourceCount INT, SeriesId INT NULL
    ohne FK, Tools TEXT, RecipeJson TEXT, CreatedAtUtc, BatchId)`. `SourceCount` bleibt stehen, wenn eine Quelle verschwindet
    („aus 26 Fotos, 2 nicht mehr in der Bibliothek“).
  - `MergedPhotoSources (ResultFileId → MergedPhotos ON DELETE CASCADE, SourceFileId → Files ON DELETE CASCADE, Position INT;
    PK (ResultFileId, SourceFileId))`, Index `IX_MergedPhotoSources_Source`.
  - `FileLinkKind` 6 = `MergedFrom`, 7 = `MergeSourceOf` für `FileLinkUndo` (Papierkorb oder Verschieben nach außen von Quelle
    bzw. Ergebnis); `UserDataCarryOver.Merges.cs` für „Neu aufbauen“ (Zuordnung über Pfade).
- **Migration `AddPhotoSeries`** (Stufe 2, nur CREATE TABLE):
  - `PhotoSeries (Id PK AUTOINCREMENT, LibraryId → Libraries CASCADE, FolderId → Folders CASCADE, Kind INT, SuggestedMethod
    INT, SuggestedProjection INT NULL, Confidence REAL, ReasonsJson TEXT (Codes, keine Namen), ItemCount INT,
    FirstCapturedAt, LastCapturedAt, CoverFileId INT NULL ohne FK (beim Lesen geprüft), Signature TEXT, State INT (0 neu,
    1 gesehen, 2 verworfen), DetectorVersion, DetectedAtUtc, ChangedAtUtc)`, Indizes (LibraryId, State, FirstCapturedAt) und
    (FolderId).
  - `PhotoSeriesItems (SeriesId → PhotoSeries CASCADE, FileId → Files CASCADE, Position INT, Role TEXT NULL, Origin INT
    (0 erkannt, 1 hinzugefügt, 2 ausgenommen); PK (SeriesId, FileId))`, Index `IX_PhotoSeriesItems_File`.
  - `FileCaptureDetails (FileId PK → Files CASCADE, SubSecMs, ExposureTime, FNumber, Iso, ExposureBias, ExposureMode,
    FocalLength35, FocusDistance, GimbalYaw, GimbalPitch, GimbalRoll, FlightYaw, SourceModifiedAtUtc, ReadAtUtc)`, alle
    Werte NULL-fähig — getrennt von `Files`, damit die heiße Galerie-Tabelle schmal bleibt.
  - `SeriesFolderScans (FolderId PK → Folders CASCADE, Signature TEXT, DetectorVersion, ScannedAtUtc)`.
  - `UserDataCarryOver.Series.cs` trägt nur den Benutzerzustand (verworfen, Origin 1/2) über die Pfade mit; erkannte Serien
    werden neu gerechnet.
- Vor beiden Migrationen läuft die Katalog-Sicherung (ADR-0069). PLAN Kap. 4 wird mit der jeweiligen Stufe nachgetragen.
- **Domain:** Entitäten `MergedPhoto`, `MergedPhotoSource`, `PhotoSeries`, `PhotoSeriesItem`, `FileCaptureDetails`,
  `SeriesFolderScan`; Enums `SeriesKind` (Burst 0, Panorama 1, ExposureBracket 2, FocusBracket 3, Interval 4,
  PanoramaBracket 5), `SeriesState` (New 0, Seen 1, Dismissed 2), `SeriesItemOrigin` (Detected 0, Added 1, Excluded 2),
  `MergeMethod` (Panorama 0, ExposureFusion 1, Denoise 2, RemovePeople 3, LongExposure 4, FocusStack 5, GroupShot 6,
  HdrPanorama 7, Timelapse 8), `PanoramaProjection` (Auto 0, Spherical360 1, Cylindrical 2, Perspective 3, Vertical 4,
  ShiftOnly 5).

### 12. Vorschau, Vorrang, Aktivitäts-Anzeige, Stapel (Mockup 28, Ansichten 11–13)

- **Vorschau vor dem Speichern:** `IMergeService.OpenPreviewSession(MergeRequest)` liest die Quellen verkleinert (lange Kante
  ≈ 1 600 px), richtet bei ≈ 0,6 MP aus und setzt ≈ 4–6 MP zusammen. Die Sitzung hält Zwischenstände im Speicher, solange das
  Fenster offen ist (nur Speicher, kein Vorrang); `UpdateAsync(options)` rechnet nur die betroffenen Schritte neu. Zwischenstände auf der Platte nur in
  `ICatalogStoragePaths.TempRoot`, beim Schließen gelöscht.
- **Volle Auflösung** aus dem Rezept (keine zweite Ausrichtung), aus Originalen bzw. DNG; `SaveAsync(session, MergeSaveOptions)
  → MergeSaveResult (FileId, BatchId)`; `EstimateAsync` liefert Pixel, Zeit, Arbeitsspeicher und Platz.
- **Vorrang nur, solange Herbert auf ein Rechnen wartet** (wie in ADR-0074, nicht für die Lebensdauer des Fensters):
  - **Vorschau:** Jede Berechnung (`OpenPreviewSession`, `UpdateAsync`) läuft in einem `ForegroundHold(ForegroundNeed.Cpu,
    "Zusammenfügen")` des Fensters. Er hält **eine** Anmeldung bei `IForegroundWork`, solange eine Berechnung läuft, und
    2 s danach (`ForegroundHold.Linger`) — schnelles Umstellen von Optionen lässt den Vorrang so nicht flackern. Ein offenes,
    untätiges Fenster hält den Hintergrund **nicht** an.
  - **Speichern:** `IForegroundWork.Begin(ForegroundNeed.Cpu, "Zusammenfügen")` vom Klick auf „Als neue Datei speichern“ bis
    zum Eintrag im Katalog. „Im Hintergrund weiterrechnen“ bzw. Schließen gibt die Anmeldung zurück und rechnet mit halben
    Kernen weiter, damit Lightbox und Galerie wieder Vorrang haben.
  - `| Gpu` nur für Hochskalieren und Gruppenfoto-Gesichter.
- **Ein schwerer Lauf zur Zeit** (`OpenCvRuntime`, Punkt 2): Vordergrund geht vor. Ein Stapel „nebenbei“ (unten) wartet vor
  dem nächsten Ergebnis bzw. Schritt, solange eine Vorschau oder ein Speichern mit Vorrang läuft, und zeigt „wartet — Vorrang
  für „Zusammenfügen““; Serien-Erkennung, Prüfsummen und Vorrat warten über den Planer ebenso.
- Gerechnet wird auf eigenem Thread (`TaskCreationOptions.LongRunning`); Abbruch zwischen Stufen, Bildern und Bändern (ein
  laufender OpenCV-Aufruf endet erst und wird dann verworfen).
- **Aktivitäts-Anzeige** (ADR-0067): `ActivityKind.Merge = 18`. Die Vorschau erscheint als Vorgang „Zusammenfügen – Vorschau“
  mit Abbrechen, ohne Eintrag unter „Zuletzt fertig“. Speichern ist ein Vorgang „Panorama zusammenfügen · 26 Fotos ·
  Überblenden (5/6) · noch ≈ 2 min · Vorrang“ mit Schritten, Restzeit, Abbrechen und danach „Panorama gespeichert“ mit
  [Öffnen] [Rückgängig]. Neue `ActivityActionKind.ShowResult = 3` („Öffnen“ bzw. „Ergebnisse zeigen“).
- **Stapel** (Stufe 2): mehrere Serien-Kacheln wählen oder „Alle 48 sichtbaren zusammenfügen…“ (Filter Kugel 360°). Ein Dialog
  (`MergeBatchDialog`) nennt Anzahl, Verfahren und Aufnahmeart je Gruppe (aus dem Vorschlag, umstellbar), Größe, Speicher- und
  Zeitschätzung, den Hinweis „ohne Einzelvorschau — unsichere werden übersprungen, jedes Ergebnis ist einzeln rückgängig“ und
  die Wahl „Nebenbei (halbe Kerne, Hintergrund läuft weiter)“ — Standard ab 3 Serien — oder „Mit Vorrang“. Der Lauf ist **ein**
  Vorgang „Zusammenfügen · 12 / 48“ mit Pause und Abbrechen; **jedes Ergebnis wird sofort in einem eigenen Batch** gespeichert
  (bei einem Absturz geht nichts verloren), „Rückgängig“ am Vorgang nimmt alle Batches des Laufs zurück. Ergebnisse unter der
  Konfidenzschwelle (Quellen nicht eingebunden, zu wenig Überlappung) werden nicht gespeichert; sie stehen unter „Details“ mit
  „Einzeln öffnen“ und behalten ihre Marke. Am Ende z. B.: „46 Panoramen gespeichert · Ergebnisse zeigen · Rückgängig“.
  Vor jedem Ergebnis prüft der Stapel den Zustand der Serie neu; was inzwischen anders zusammengefügt wurde, überspringt er.

### 13. Versteckte Bibliothek (ADR-0049; Mockup 28, Ansicht 17)

- Alles läuft gleich, im Katalog des Containers: Serien, Erkennung, `FileCaptureDetails`, Verknüpfungen.
- Zwischenstände, Vorschau-Dateien und FFmpeg-Ausgabe nur in `ICatalogStoragePaths.TempRoot`, Probe-Vorschauen unter
  `ThumbnailsRoot`, das Ergebnis neben der ersten Quelle (also im Container).
- OpenCL aus (kein Kernel-Cache außerhalb); externe Prozesse bekommen `TEMP`/`TMP` = `TempRoot`; FFmpeg ohne Bericht
  (`-nostats -loglevel error`).
- Das Protokoll nennt nur Verfahren und Id, nie Titel, Ordner- oder Dateinamen. „Im Explorer zeigen“ in der Fertig-Ansicht ist
  gesperrt.
- Ein externes Werkzeug (Hugin, falls es nach Spike 20 kommt) bleibt in der versteckten Sitzung gesperrt, bis belegt ist, dass es
  nichts außerhalb schreibt.

### 14. OneDrive-Platzhalter (Spike 19, ADR-0077; Mockup 28, Ansichten 2, 12 und 16)

- Die Erkennung lädt **nie** herunter. Platzhalter (zentrale Prüfung `CloudFiles.IsOnlineOnly` aus ADR-0077; Recall bzw.
  Offline = nur online) und Dateien unter Offline-Wurzeln zählen nur in Stufe A mit ihren Katalogdaten; ein
  DJI-Ordner wird so auch in OneDrive erkannt. Stufe B und C lassen sie aus; die Serie bekommt den Grund „n Fotos nur in
  OneDrive“ und eine niedrigere Sicherheit. Ein späterer Lauf nimmt sie auf, sobald sie lokal sind (Ordner-Signatur).
- Das Flyout zeigt, was ausgelassen ist („3 Ordner nur in OneDrive“).
- Zusammenfügen braucht die Pixel: Das Fenster fragt „5 von 26 Fotos liegen nur in OneDrive (≈ 120 MB) — zum Zusammenfügen
  herunterladen?“ [Herunterladen und fortfahren] [Ohne diese Fotos]. Nicht erreichbare Dateien auf Offline-Laufwerken werden
  genannt, nie als „fehlt“ gewertet (PLAN Kap. 12). Ergebnisse in OneDrive-Ordnern lädt OneDrive hoch (große Dateien).

### 15. Hochskalieren danach (optional; Mockup 28, Ansichten 5–10, aktiv gezeigt in 6)

- **Erst nach dem Zusammenfügen**, nie vorher: ein KI-Modell erfindet jedes Einzelbild anders und stört Merkmalssuche, Median
  und Fusion; außerdem dauerte es n-mal so lange.
- Im Fenster unter „Ergebnis“: „Danach hochskalieren 2× | 4×“ mit dem Modell aus „Foto verbessern“ (Real-ESRGAN und die übrigen
  Hochskalier-Modelle, ADR-0071). Neu: `IPhotoEnhanceService.UpscaleFileAsync(inputPath, outputPath, EnhanceUpscaleOptions,
  progress, ct)` neben `RenderAsync(fileId, …)` — derselbe `OnnxUpscaler`, Natürlichkeit und Körnung.
- **Grenzen** (aus `PhotoEnhanceService`): Ergebnis höchstens 64 MP, Ladekante höchstens 10 000 px, JPEG-Kante höchstens
  65 535 px. Also 2× nur für Zusammenfüge-Ergebnisse bis 16 MP, 4× nur bis 4 MP, jeweils mit langer Kante ≤ 10 000 px. Sonst ist
  der Haken ausgegraut mit Grund („Panorama hat 143 MP — volle Auflösung statt Hochskalieren wählen“). Zeit aus der vorhandenen
  Schätzung von „Foto verbessern“ (grob, je Megapixel), angezeigt neben „Speichern“. Fehlt das Modell: „Modell „…“ laden…“ wie in
  der Verbessern-Leiste.
- Sinnvoll vor allem für Entrauschen, HDR und Gruppenfoto aus Handyfotos; bei Panoramen fast nie. Für Stapel aus der Hand ist
  „Mehr Details aus der Serie“ (Punkt 5) die echte Alternative.
- Es entsteht **eine** Datei; das Rezept nennt „merge:hdr+upscale“. Wer danach weiter verbessern will, nutzt „Foto verbessern“ am
  Ergebnis — daraus wird eine normale Fassung.

### 16. Abgrenzung zu „Foto verbessern“

- **Geraderichten (Horizont), Perspektive korrigieren und Himmel verbessern (kein Himmeltausch)** sind Einzelbild-Werkzeuge
  und gehören in die Leiste „Foto verbessern“ (eigener Nachtrag zu ADR-0071 mit eigenem Mockup), nicht in das Fenster
  „Zusammenfügen“. Sie können später OpenCV-Bausteine aus `Lumora.Imaging` nutzen (Hough-Linien, Vier-Punkt-Entzerrung,
  Himmelsmaske mit lokalem Kontrast/Dunst).
- „Horizont gerade“ im Panorama ist die Wellenkorrektur der Panorama-Kette, kein Einzelbild-Werkzeug.
- Das Fenster „Zusammenfügen“ bietet nach dem Speichern nur den Sprung „Danach verbessern…“ (öffnet die Verbessern-Leiste mit
  dem Ergebnis).

### 17. Einstellungen › Zusammenfügen (Mockup 28, Ansicht 15)

Neuer Reiter nach „Verbessern“:

- **Serien erkennen:** an/aus, Arten, Zeitabstand Serienbild (2 s) und Panorama (15 s), mindestens 3 Fotos, Verworfene zeigen,
  „Serien neu erkennen“.
- **Ergebnis:** Ablage (neben dem ersten Einzelbild | Unterordner „zusammengefügt“), „Drohnen-Panorama-Ordner: eine Ebene höher
  ablegen“ (aus), Dateinamen-Zusätze je Verfahren (`_panorama`, `_hdr`, `_entrauscht`, `_ohne-leute`, `_langzeit`, `_fokus`,
  `_gruppenfoto`, `_hdr-panorama`, `_zeitraffer`), JPEG-Qualität 92, TIFF 16 bit bei RAW-Quellen (aus), Standardgröße je
  Aufnahmeart, gemeinsame Tags übernehmen (an), Quellen zusammengefügter Serien einklappen (an).
- **Rechnen:** Stapel ab n Serien „nebenbei“ (3).
- **Werkzeuge:** OpenCV (eingebaut, Version, geladen ja/nein), Raw-Bilderweiterung (gefunden / fehlt mit Verweis auf den
  Microsoft Store), FFmpeg (gefunden / fehlt), Hugin nur, wenn Spike 20 es vorsieht.

### 18. Tests und Prüfung

- **Eigenes Testprojekt `tests/Lumora.Imaging.Tests`** (xUnit + FluentAssertions, referenziert `Lumora.Imaging` und damit
  OpenCvSharp mit nativer DLL), in `Lumora.slnx` eingetragen. `tests/Lumora.Tests` bleibt frei von nativem OpenCV (Punkt 2);
  dort bleiben die Tests der Services-Teile (`CreateMergedAsync`, Migrationen, Galerie-Abfragen, Planer), die WIC-Teile aus
  `Wpf/Merge/` gehen nach `tests/Lumora.Wpf.Tests`. Stufe 1 ergänzt im Skill-Profil der CLAUDE.md unter „Checks“ die Zeile
  `imaging: dotnet test tests/Lumora.Imaging.Tests --nologo -v q (src/Lumora.Imaging/**, tests/Lumora.Imaging.Tests/**)` und
  nimmt `imaging` in die Pre-Commit-Checks auf. Verworfen: Imaging-Tests in `tests/Lumora.Tests/Imaging/` (bräuchte keine
  Profilzeile, zöge aber die native DLL in das einzige Unit-Testprojekt und widerspräche Punkt 2).
- Alle Bilder entstehen synthetisch im Test: prozedurale Szene → überlappende Ausschnitte mit bekannter Verschiebung, Drehung
  und Verstärkung → Panorama (PSNR/SSIM gegen die Wahrheit); simulierte Belichtungen; verrauschte Kopien (PSNR-Gewinn beim
  Entrauschen); wandernde Flecken als „Leute“ (Median); lokal unscharfe Zonen (Fokus-Stapel).
- Erkenner-Tests mit erfundenen Katalogzeilen nach den Mustern 26/21/9/3 (Neigung +13/−17/−47/−75°, Gier in 45°-Schritten),
  Reihen mit `ExposureMode` 2, Intervallen, Platzhaltern und Gegenbeispielen.
- Plan-Test der Galerie-Abfragen, Planer-Test für `BackgroundJob.Series`, Vorrang-Test analog `EnhanceForegroundTests`,
  Speichern/Rückgängig/„Neu aufbauen“ analog den Fassungen.
- Metadaten-Tests (Punkt 10): erstes Bild ohne Ort → Ort der nächsten Quelle mit Ort; echtes GPS vor geschätztem; keine
  Quelle mit Zeit bzw. Ort → leer, nie das Erstelldatum; der geschriebene DNG-Block enthält Höhe und GPS-Zeit, und nach dem
  Nachlesen bleibt `GeoAccuracy.Exact`; die App-Verbindung liefert das Ergebnis im Zeitfenster und Kartenausschnitt seiner
  Einzelbilder.
- Rauchtest `SmokeScenario.Merge.cs` mit zur Laufzeit erzeugten Bildern (keine externen Assets). Prüfung der versteckten Sitzung:
  nach einem Lauf ist außerhalb des Containers nichts entstanden.
- Der Mess-Harness aus Spike 20 wandert nach `tests/Lumora.PerfTests`; echte Fotos nur über eine `LUMORA_*`-Variable aus
  `werkzeuge`, nie ins Repo, keine Dateinamen im Bericht.

### 19. Bau-Stufen (Reihenfolge der Verfahren von Herbert; Einordnung der Serien-Erkennung und Teilung des Panoramas: Claudes Entscheidung)

Von Herbert stammt die Reihenfolge Panorama-Spike auswerten → Konzept → Panorama → Belichtungsreihe/Entrauschen/Leute
entfernen/Langzeit → Fokus-Stapel/Zeitraffer/HDR-Panorama → Gruppenfoto. **Eigene Ergänzung (Claude), bei der Abnahme zu
bestätigen:** Die Serien-Erkennung ist eine eigene Stufe 2 zwischen den beiden Panorama-Stufen, und Panorama ist in Stufe 1
(Fundament, aus der Auswahl) und Stufe 3 (RAW/DNG, Größenwahl, bessere Lückenfüllung) geteilt. Grund: Stufe 1 liefert schnell
ein nutzbares Panorama aus der freien Auswahl, ohne auf die Erkennung zu warten; die 110 Drohnen-Ordner lassen sich erst mit
der Erkennung und dem Stapel (Stufe 2) bequem abarbeiten, und RAW, 16K und „Voll“ prüft erst Stufe 3 am ganzen Stapel. Die
übrigen Verfahren folgen danach in Herberts Reihenfolge (Stufen 4–6).

0. **Klären (nur Docs):** Spike 20 auswerten (`docs/spikes/20-panorama.md`: Bildvergleich gegen Photoshop an je einem
   360°-Drohnensatz, Handy-Schwenk, Weitwinkel 3 × 3 und Vertikal; Nähte, Belichtung, Lücken, Laufzeit, Speicherspitze bei voller
   Auflösung; zentrale Frage: Aufnahmeart wählbar und absolute Lage für 2 : 1?). Werkzeugwahl als Nachtrag hier. Mockup 28
   abnehmen lassen, ADR auf Accepted, Nachtrag ADR-0074 (Serien 3, Prüfsummen 4, Vorschaubilder auf Vorrat 5 — abgeglichen mit
   dem Nachtrag 0.5.40, sobald der auf main ist), PLAN Kap. 3/4/7/15, je Stufe ein neutral formuliertes GitHub-Issue (keine
   Dateinamen).
1. **Fundament + Panorama aus der Auswahl:** Projekt `Lumora.Imaging`, `OpenCvRuntime`, WIC-Leser/-Schreiber, Migration
   `AddMergedPhotos`, `CreateMergedAsync` mit Rückgängig, `FileLinkUndo` 6/7, Carry-Over, `IMergeService` (Analyse,
   Vorschau-Sitzung, Speichern), Panorama mit allen Aufnahmearten nach dem Spike-Weg (Kugel 360° als 2 : 1 mit einfacher Füllung
   und GPano), Vorschlag aus der Auswahl (Klassifizierer auf Dateiköpfen und Vorschaubildern), Fenster (nur Panorama aktiv,
   übrige „kommt später“), Rechtsklick in Galerie, Liste und Lightbox (Zeit-Nachbarn; damit auch aus Album und aus einer Story
   geöffneter Lightbox) und Aktionsleiste, „auch ins Album“, `ActivityKind.Merge` mit Vorrang nur beim Rechnen, Ergebnis-Marke,
   Lightbox-Zeile, Suchen ▸ Quellen/Ergebnis, versteckte Sitzung, Testprojekt `Lumora.Imaging.Tests` mit Profilzeile `imaging`,
   Tests und Rauchtest.
   *Abnahme:* ein 9-Bilder-Weitwinkel und ein Handy-Schwenk ergeben je ein Panorama mit Vorschau; Rückgängig räumt Datei und
   Verknüpfungen weg; in der versteckten Bibliothek entsteht nichts außerhalb des Containers.
2. **Serien-Erkennung + Angebot in der Galerie:** Migration `AddPhotoSeries`, `CaptureDetails` im Probe, Erkennung Stufe A–C,
   `BackgroundJob.Series` (Vorrang 3, Prüfsummen 4, Vorrat 5; `HasWaitingAhead`), `ActivityKind.Series`, Platzhalter-Regel, Marke und Punkt, Chip mit Flyout,
   eine Kachel je Serie, Serien-Leiste, Ein-Klick, Keine Serie / Anpassen / Verworfene, Suchen ▸ Gleiche Serie, Quellen
   einklappen, vorhandene Ergebnisse erkennen, Stapel, Einstellungen (Teil Serien). Angeboten werden zunächst Panoramen;
   Belichtungsreihen und Serienbilder werden schon gespeichert.
   *Abnahme:* alle 110 DJI-Ordner erkannt (48 Kugel, 43 Zylinder, 6 Perspektive, 3 Vertikal, die übrigen 10 nach den
   Gimbal-Winkeln), kein Platzhalter heruntergeladen, der Erstlauf auf Herberts großer Bibliothek blockiert Galerie und Lightbox
   nicht spürbar.
3. **Panorama vollständig:** RAW/DNG über die Raw-Bilderweiterung mit Rückfall, Größenwahl mit Speicherprüfung (16K / Voll),
   TIFF 16 bit wahlweise, bessere Lückenfüllung (Inpainting, LaMa wenn geladen), Probe-Vorschauen in der Serien-Leiste, Ablage
   „eine Ebene höher“, optional Hugin, falls Spike 20 es ergibt.
   *Abnahme:* alle 48 Kugel-Sätze im Stapel ohne Absturz auf Herberts Rechner (32 GB, Spike 02); Ergebnis neben Photoshop
   vergleichbar (Herbert urteilt).
4. **Belichtungsreihe, Entrauschen (mit „Mehr Details“), Leute entfernen, Langzeit** samt `FrameAligner`, Vorher/Nachher,
   Masken, Geister entfernen; Serien-Arten Belichtungsreihe und Serienbild werden angeboten; **Hochskalieren danach**.
   *Abnahme:* synthetische Tests (PSNR-Gewinn, entfernter Fleck) und Herberts Serien.
5. **Fokus-Stapel, Zeitraffer, HDR-Panorama**; Serien-Arten Fokusreihe, Intervall, Panorama-Belichtungsreihe.
6. **Bestes Gruppenfoto** (zuletzt, aufwendigstes). Danach Abschluss der Welle mit MINOR-Sprung.

> Die Abnahme 2026-11-18 ergänzt diese Liste (Nr. 2, 3 und 9): Stufe 3 enthält zusätzlich die Wahl „Mit Hugin rechnen“ und die
> eigene 16-bit-Entwicklung der DNG; danach folgt eine eigene Stufe 3b (360°-Rundum-Ansicht in der Lightbox); die
> Einzelbild-Werkzeuge Geraderichten, Perspektive und Himmel kommen nach Stufe 6. Stufe 1 ist gebaut (0.5.46 Teil A, 0.5.47
> Teil B), Stufe 2 ebenso (0.5.52 Teil A: Erkennung, Schema, Hintergrund, Dienste — Nachtrag 0.5.52; 0.5.53 Teil B: Oberfläche —
> Nachtrag 0.5.53, Befunde 0.5.54) und von Herbert am 2026-11-26 abgenommen (Abschnitt „Abnahme Stufe 2 — 2026-11-26“ am Ende).
> Stufe 3 ist dreigeteilt: Teil A (ohne Oberfläche — eigene 16-bit-Entwicklung der DNG, TIFF 16 bit, Größenwahl, Lückenfüllung mit
> LaMa, Probe-Vorschau als Dienst) gebaut in 0.5.56 (Nachtrag 0.5.56), Teil B (Oberfläche samt den Resten aus Stufe 2) gebaut in 0.5.57
> (Nachtrag 0.5.57), Teil C (Hugin als Wahl) gebaut in 0.5.58 (Nachtrag 0.5.58).

### 20. Ausblick (nicht Teil dieses Vorhabens)

- Einzelbild-Werkzeuge Geraderichten, Perspektive, Himmel verbessern in „Foto verbessern“ (Punkt 16).
- Highlights und Storys (ADR-0057/0058) nutzen `PhotoSeries` als Gruppe und zeigen das Ergebnis statt seiner Quellen.
- 360°-Rundum-Ansicht in der Lightbox für Kugel-Panoramen (bis dahin flach in 2 : 1, GPano für andere Programme).
- Pinsel „aus Foto n übernehmen“ für Leute entfernen und HDR.
- Gemeinsames Foto-Menü in der Story-Seite (ADR-0068 nennt sie, gebaut ist dort nur „Als Titelbild für ▸“). Bis dahin startet
  Zusammenfügen aus einer Story über die Lightbox (Punkt 7).

### 21. Mockup 28 (`mockups/28-serien-zusammenfuegen.html`)

**Abgenommen 2026-11-18 mit Abweichungen (siehe „Abnahme 2026-11-18“).** Eine HTML-Datei ohne externe Abhängigkeiten, Tokens 1:1 aus Mockup 08 (dazu
`--warning-soft`/`--smoke` wie 10/13/14/18/26), Galerie-Rahmen wie 18/24/26, dunkle Bühne und Lightbox wie 13, Aktivitäts-Anzeige
wie 15; Hell/Dunkel, beim Öffnen nach der Systemeinstellung wie 08/13. Oben die Ansichten-Leiste, darunter je Ansicht die
Zustände, unter dem Fenster eine Erläuterung mit Verweis auf die Punkte dieses ADR. Die Ansichten (Zustände in Klammern):

| Nr. | Ansicht (Knopf) | Zeigt | Punkte |
|---|---|---|---|
| 1 | Marken | Galerie mit Marke „Serie · n Fotos“ nur auf dem ersten Foto, Punkt mit Tooltip auf den übrigen, Häkchen nach dem Zusammenfügen, Ergebnis-Marke „Panorama · aus 26 Fotos“, eingeklappte Quellen, Erkennung still in der Aktivitäts-Anzeige | 4, 9 |
| 2 | Filter „Serien“ (Flyout offen, nur Kacheln) | Chip „Serien · 12 neu“, Flyout mit Arten (Panorama 110 = 48 Kugel, 43 Zylinder, 6 Perspektive, 3 Vertikal, 10 andere), Zustand (2 zusammengefügt → 108 offen), „Eine Kachel je Serie“, Stand mit OneDrive-Ordnern, Stapel „Alle 108 sichtbaren zusammenfügen…“; Kacheln mit Stapel-Rand und Ein-Klick-Knopf | 9, 12, 14 |
| 3 | Geöffnete Serie (Serien-Leiste, Verfahren ▾, Serie anpassen) | statt Aufklappen: Bedingung „Serie: …“ + Serien-Leiste mit Gründen, Probe-Vorschau, Ein-Klick mit ▾ („passt“/„eher nicht“), Anpassen mit Haken | 9 |
| 4 | Rechtsklick (Mehrere Fotos, Foto einer Serie, Marke, Suchen ▸, Liste, Lightbox, Lightbox → Fenster, Aus einem Album, Gesperrt) | Bearbeiten ▸ „5 Fotos zusammenfügen…“ neben „5 Fotos verbessern…“ / „Serie mit 26 Fotos zusammenfügen…“, bei Mehrfachauswahl ohne Öffnen und Eigenschaften, Aktionsleiste, Menü der Marke, Suchen ▸ „Gleiche Serie“ / „Zusammengefügtes Ergebnis“, dasselbe Menü in der Listenansicht und in der Lightbox („Zusammenfügen…“ bei einem Foto ohne Serie, auch aus einer Story geöffnet), das Fenster danach mit den Zeit-Nachbarn noch nicht angehakt, Start aus einem Album, gesperrt bei gemischten Bibliotheken | 7, 8, 9 |
| 5 | Panorama (Automatisch, Kugel 360°, Zylinder, Perspektive, Vertikal, Nur verschieben, Stufe 1, HDR-Panorama) | Fenster mit Verfahrensliste und „Warum dieser Vorschlag“, Vorschau mit Zuschnitt, Lücken und Nähten, Filmstreifen mit Rollen, alle Aufnahmearten als Kacheln mit Skizze, Zuschnitt, Quelle JPEG/RAW, Größe mit Speichergrenze, Hochskalieren ausgegraut; Stufe 1 mit „kommt später“; HDR-Panorama mit Gruppen | 5, 6, 8, 15 |
| 6 | Belichtungsreihe (Natürlich, Kräftig) | Vorher/Nachher gegen die mittlere Belichtung, Geister, Ausrichten, „Danach hochskalieren“ 2× aktiv, 4× mit Grenze ausgegraut | 5, 15 |
| 7 | Serienbild (Entrauschen, Leute entfernen, Langzeit) | Entrauschen mit „Mehr Details aus der Serie“, Leute entfernen mit Maske „veränderte Stellen“, Langzeit Weich/Lichtspuren | 5 |
| 8 | Fokus-Stapel | Überlagerung „Schärfe-Herkunft“, Ausrichten mit Maßstab, Halo-Hinweis | 5 |
| 9 | Gruppenfoto | Grundbild mit Gesichtsrahmen, je Person eine Leiste mit Marken, unsichere Zuordnung bleibt | 5 |
| 10 | Zeitraffer | Abspielfläche, Bilder je s mit Länge, 1080p/4K, Ausschnitt, FFmpeg-Zustand | 5 |
| 11 | Speichern → Fertig (Vor dem Speichern, Rechnet, Fertig) | Schätzung, Schrittliste mit Vorrang (nur solange gerechnet wird) und „Im Hintergrund weiterrechnen“, Fertig-Ansicht mit Kennzeichnung „aus 26 Fotos zusammengefügt“, Rückgängig, Danach verbessern…; gestartet aus einem Album („auch ins Album …“, `IAlbumService.AddFilesAsync`) | 7, 8, 10, 12 |
| 12 | Stapel | Dialog „48 Panoramen zusammenfügen“ mit Gruppe, Schätzung, „ohne Einzelvorschau“, OneDrive, Nebenbei/Mit Vorrang | 12, 14 |
| 13 | Aktivitäten (Speichern läuft, Vorschau, Fertig-Meldung) | Speichern als einziger laufender Vorgang mit Schritt und Vorrang; Stapel „Zusammenfügen · 12 / 48“ (ein Vorgang), Serien erkennen, Prüfsummen (Vorrang 4) und Vorschaubilder auf Vorrat (Vorrang 5) unter „Wartet — Vorrang für „Zusammenfügen““; Zuletzt fertig mit Ergebnisse zeigen/Rückgängig; Galerie dahinter ohne Serien-Filter | 4, 12 |
| 14 | Lightbox | Ergebnis zuerst, Zeile „Zusammengefügt aus 26 Fotos · Quellen zeigen · Neu berechnen…“, Info-Abschnitt „Zusammengefügt“ | 10 |
| 15 | Einstellungen | Reiter „Zusammenfügen“: Serien erkennen (Vorrang 3 der Datei-Spur), Standard-Arten, Ergebnis, Rechnen (Vorrang nur beim Rechnen, nicht für das offene Fenster), Werkzeuge | 4, 12, 17 |
| 16 | Hinweise (OneDrive, RAW nur Vorschau, Speicher, Bibliotheken gemischt, Teil einer Serie, Mehrere Serien) | Rückfragen und Warnstreifen im Fenster, gesperrter Menüeintrag | 6, 7, 8, 14 |
| 17 | Versteckt (Galerie, Fertig) | gleiche Bedienung in der versteckten Sitzung mit eigenen Zahlen (7 Serien · 74 Fotos, Chip „3 neu“, keine OneDrive-Marke — der Container ist ein eingehängtes Laufwerk ohne Platzhalter), Übersicht „alles bleibt im Container“, „Im Explorer zeigen“ gesperrt | 13 |

Alle Fotos sind CSS-Verläufe und Platzhalter-Formen, Gesichter neutrale Kreise; Namen, Ordner, Alben und Dateinamen sind
erfundene Muster, keine echten Dateinamen, Ordner, Orte oder Gesichter, nur Zahlen (110 / 48 / 43 / 6 / 3, 26 Fotos, 51 s).
Die offenen Punkte „Quellen einklappen“, „Klick auf die Kachel-Marke“ und „Stapel ohne Einzelvorschau“ zeigt das Mockup als
Entwurf; sie sind bei der Abnahme zu bestätigen.

## Begründung

- **Ein Fenster statt Assistent:** Verfahren, Vorschau und Optionen nebeneinander sparen einen Schritt und zeigen sofort, warum
  Lumora etwas vorschlägt; aus einer sicheren Serie öffnet sich das Fenster gleich mit laufender Vorschau — der Ein-Klick-Weg,
  den Herbert will.
- **Serien still im Planer:** Sie kosten fast nichts (Katalog, dann nur Dateiköpfe der Kandidaten, Bildprüfung nur auf
  Vorschaubildern), halten sich an Vorrang und Pause und melden sich nur über einen Zähler. Vorrang 3 vor Prüfsummen und
  Vorrat, weil sie nur Dateiköpfe lesen, schnell fertig sind und sichtbaren Nutzen bringen; Prüfsummen und Vorrat lesen ganze
  Dateien und würden die Erkennung in einer großen Bibliothek um Stunden bis Tage verschieben. Gegenüber allem, worauf
  Herbert wartet, bleibt sie die niedrigste Arbeit (Punkt 4).
- **Vorrang nur beim Rechnen:** ADR-0074 gibt Vorrang nur, solange der Benutzer wirklich wartet. Ein offenes, untätiges
  Fenster würde sonst alle Hintergrund-Aufgaben unbegrenzt anhalten.
- **Ordnergrenze:** Drohne, Kamera und Handy legen eine Serie in einen Ordner. Die Grenze hält die Erkennung inkrementell
  (Ordner-Signatur), billig und frei von Fehlalarmen über Ordner hinweg.
- **Eine Kachel je Serie statt Aufklappen:** nutzt die vorhandene Galerie-Abfrage, bleibt mit Virtualisierung, Seiten und
  Automation-Blättern verträglich; die Serien-Leiste zeigt Gründe und Knöpfe an einer Stelle.
- **Abgeleiteter Zustand „zusammengefügt“:** Rückgängig, Papierkorb und „Neu aufbauen“ brauchen keine Sonderfälle.
- **Eigene n : 1-Beziehung:** `PhotoVariants` ist 1 : 1; Marke, Einklappen und „Quellen zeigen“ brauchen alle Quellen.
- **Gleicher Datei-Vorgang wie Fassungen:** Scan-Sperre, eigene Pfade, Protokoll, Aktivitäts-Anzeige und Rückgängig ohne neuen
  Mechanismus; eigener `OperationType`, damit Protokoll und Fehlerbilder unterscheidbar bleiben.
- **Eigenes Projekt `Lumora.Imaging`:** natives OpenCV bleibt aus Services, Data und deren Tests heraus; Imaging braucht aber
  Katalog, Datei-Vorgänge, Planer und Aktivität aus den Services — deshalb wie AppConnect über den Services. Folgerichtig
  bekommt es ein eigenes Testprojekt mit eigener Profilzeile (Punkt 18).
- **Schnittstelle vor Werkzeug:** Der Probe-Lauf zeigt, dass OpenCvSharp die Aufnahmeart nicht direkt wählen lässt. Mit der
  zweiphasigen Schnittstelle hängen Oberfläche, Rezept und Stapel nicht am Ergebnis von Spike 20.
- **Hochskalieren erst danach:** einmal statt n-mal und ohne Störung der Ausrichtung; die Grenzen von ADR-0071 gelten unverändert.
- **Stapel mit einem Batch je Ergebnis:** Ein Lauf über 48 Kugeln dauert Stunden; ein Absturz darf fertige Ergebnisse nicht
  verlieren, Rückgängig bleibt trotzdem für den ganzen Lauf möglich.

## Konsequenzen

### Positiv
- Herberts Panoramen, Belichtungsreihen und Serien entstehen in Lumora, mit Vorschau, Rückgängig und ohne Photoshop.
- Einzelbilder bleiben unverändert; jedes Ergebnis ist eine normale Datei mit Katalogzeile, Datum, Ort und Verknüpfung zu den
  Quellen.
- 110 Drohnen-Panoramen lassen sich mit einem Stapel abarbeiten; schon vorhandene Photoshop-Ergebnisse werden erkannt.
- Die versteckte Bibliothek und OneDrive-Ordner verhalten sich wie gewohnt (nichts außerhalb, kein stiller Download).

### Negativ
- Das portable Paket wächst um ≈ 69 MB (gepackt weniger); kein ARM64. Lädt die native DLL nicht (VC-Laufzeit, Virenscanner),
  fällt das Merkmal aus.
- Volle Auflösung braucht viel Speicher und Zeit (Kugel ≈ 450 MP, 16-bit-Pyramiden geschätzt 8–12 GB); deshalb 16K als
  Standard. Ein nativer OpenCV-Absturz im Prozess kann Lumora beenden (Hilfsprozess erst, wenn Spike 20 es nahelegt).
- Abbrechen wirkt nur zwischen Stufen, Bildern und Bändern; bei einer großen Kugel kann das dauern.
- RAW-Farben weichen ohne Kameraprofil und Objektivkorrektur von Lightroom/Photoshop ab; die Raw-Bilderweiterung kann auf anderen
  PCs fehlen.
- Fünf neue Tabellen in zwei Migrationen, zwei neue Hintergrund-/Vorgangsarten, eine weitere Galerie-Spalte.
- Lückenfüllung bei 360° erreicht nicht die inhaltsbasierte Füllung von Photoshop; Parallaxe und Bewegung erzeugen
  Doppelkonturen; Halos beim Fokus-Stapel, Geister bei HDR, sichtbare Übergänge am Gesichtsrand beim Gruppenfoto.
- Große Ergebnisse (134–450 MP) sind in Lightbox, Vorschaubildern und Diashow ungetestet (Dekodierzeit, Speicher, 100-%-Zoom).
- Der Stapel ohne Einzelvorschau ist eine bewusste Ausnahme von „Vorschau vor dem Speichern“ (nur auf ausdrücklichen Start).

### Neutral
- Neue Werte: `BackgroundJob.Series` (Vorrang 3; Prüfsummen 4, Vorschaubilder auf Vorrat 5), `ActivityKind.Merge = 18`,
  `ActivityKind.Series = 19`,
  `ActivityActionKind.ShowResult = 3`, `OperationType.CreateMerged = 16`, `FileLinkKind` 6/7; Nachrichten
  `SeriesChangedMessage`, `MergeSavedMessage`.
- Settings `series.*` und `merge.*` in der Settings-Tabelle des jeweiligen Katalogs.
- FFmpeg (Zeitraffer) und die Raw-Bilderweiterung bleiben Sache des Benutzers; ohne sie sind die Verfahren ausgegraut bzw. nutzen
  JPEG.

## Alternativen

- **Hugin als Haupt-Werkzeug** (cpfind, autooptimiser, nona, enblend): ausgereift bei Kugel und Parallaxe, aber GPL, eigene
  Installation, externer Prozess mit eigenen Temp-/Konfigurationsdateien (versteckte Sitzung), keine Vorschau aus dem Speicher
  → nur als Option nach Spike 20, vom Benutzer installiert, nie im Paket.
- **Photoshop/Lightroom weiter nutzen (Lumora übergibt per Skript, übernimmt das Ergebnis):** Abo und Installation nötig, keine
  Steuerung der Aufnahmeart aus Lumora, kein Stapel über 110 Ordner, Spuren außerhalb des Containers und Adobe-Cloud bei der
  versteckten Bibliothek → verworfen. Vorhandene Photoshop-Ergebnisse werden aber erkannt und verknüpft (Punkt 4).
- **Alles in „Foto verbessern“:** „Verbessern“ ist eine Leiste für **ein** Foto in der Lightbox mit 1 : 1-Fassung; Zusammenfügen
  braucht eine Auswahl, Serien, eine n : 1-Beziehung und ein großes Vorschaufenster → eigenes Fenster. Geteilt werden
  Datei-Vorgang, Hochskalieren, Einstellungs-Aufbau und Marken-Muster.
- **`PhotoVariants` weiterverwenden:** nur ein Original je Fassung → verworfen (Punkt 10).
- **Entwurf „Werkzeug zuerst“ ganz** (zweiseitiger Assistent, Serien nur als leichte Marke): ein Schritt mehr bis zur Vorschau,
  Serien schwer zu korrigieren, gespeicherter Zustand „zusammengefügt“ → als Ganzes verworfen, Einzelideen übernommen (Kontext).
- **Serien-Ansicht mit Aufklappen in der Galerie** (aus Entwurf A): Einfügen in die virtualisierte, seitenweise Liste bei
  Automation-Blättern ist riskant → „eine Kachel je Serie“ + Serien-Leiste.
- **Serien über Ordner hinweg:** teurer, mehr Fehlalarme → verworfen; die freie Auswahl deckt das ab.
- **Hochskalieren vor dem Zusammenfügen:** n-mal so lange, KI-Details stören Ausrichtung, Median und Fusion → verworfen.
- **Ergebnis nur als Rezept (Bild bei Bedarf berechnen):** andere Programme sehen nichts, jedes Öffnen rechnet neu → verworfen.
- **OpenCV in einem Hilfsprozess:** schützt vor nativen Abstürzen und Speicherspitzen, braucht aber einen WIC-freien Dekoder und
  Datenübergabe großer Puffer → vorerst nicht; Entscheidung nach Spike 20.
- **Ergebnis überschreibt die Einzelbilder bzw. löscht sie:** widerspricht der Vorgabe → ausgeschlossen.

## Offene Punkte (vor dem Bau)

> Alle Punkte dieser Liste hat Herbert am 2026-11-18 entschieden — siehe „Abnahme 2026-11-18“ am Ende. Die Liste bleibt als
> Verlauf stehen.

- **Spike 20 (liegt vor, gelb):** Herberts Urteil über die Vergleichsbilder und Abnahme der Vorschläge im Nachtrag
  (eigene Kette, eigene DNG-Entwicklung, Hochskalieren gedämpft, Hilfsprozess). Nicht gemessen: 3 × 3, Vertikal und 21er
  Drohnen-Schwenk; die Kugel nur als Horizontstreifen.
- **Vorrang der Serien-Erkennung:** Herbert wünschte „niedrigen Vorrang“. Entwurf: niedrigste Arbeit gegenüber allem, worauf er
  wartet, aber Vorrang 3 in der Datei-Spur **vor** Prüfsummen (4) und Vorschaubildern auf Vorrat (5), weil sie nur Dateiköpfe
  liest. Bestätigen — oder Vorrang 5 hinter beide (Serien erscheinen dann erst nach deren Erstlauf)?
- **Bau-Reihenfolge:** Serien-Erkennung als eigene Stufe 2 und Panorama geteilt in Stufe 1 und 3 sind Claudes Ergänzung zu
  Herberts Reihenfolge (Punkt 19). Bestätigen?
- **Schreibweise:** Herberts Name „Zusammenfügen …“ steht in Menü und Knöpfen als „Zusammenfügen…“ ohne Leerzeichen, wie alle
  Einträge des Foto-Menüs („Foto verbessern…“); Mehrfachauswahl „5 Fotos zusammenfügen…“, Serie „Serie mit 26 Fotos
  zusammenfügen…“ (Punkt 1). Bestätigen?
- **Start aus einer Story** nur über die Lightbox, Ergebnis nicht automatisch in der Story (Punkt 7) — reicht das?
- **Quellen einklappen** standardmäßig an? (Entwurf: an.) Bei der Abnahme von Mockup 28 bestätigen.
- **Klick auf die Kachel-Marke:** Serie zeigen (Entwurf) oder gleich das Fenster öffnen? Bei der Abnahme entscheiden.
- **Ablage bei Drohnen-Ordnern:** neben dem ersten Einzelbild (Herberts Wunsch, Standard) — Option „eine Ebene höher“ behalten?
- **Bewertung und Tags:** nur gemeinsame Tags, keine Sterne/Favorit — abweichend von „Foto verbessern“. Bestätigen?
- **Stapel ohne Einzelvorschau** als erlaubte Ausnahme von „Vorschau vor dem Speichern“ — bestätigen?
- **Ergebnisgröße:** Kugel 360° Standard 16K, JPEG Q92, TIFF 16 bit nur auf Wunsch — oder volle Auflösung als Standard, wenn der
  Speicher reicht?
- **Die 10 DJI-Ordner** außerhalb der Muster 26/21/9/3: abgebrochene Aufnahmen oder andere Modi? Entwurf: Aufnahmeart aus den
  Gimbal-Winkeln, bei Unsicherheit „Automatisch“ ohne Ein-Klick-Vorschlag.
- **„Augen zu“ beim Gruppenfoto:** 2d106det aus dem buffalo_l-Archiv als eigener Eintrag in „Modelle & Daten“ — einverstanden?
- **360°-Rundum-Ansicht** in der Lightbox als eigene Stufe nach Stufe 3?
- **Reihenfolge der Einzelbild-Werkzeuge** (Geraderichten, Perspektive, Himmel) gegenüber den Stufen 4–6.

## Referenzen

- Mockup `mockups/28-serien-zusammenfuegen.html` (abgenommen 2026-11-18 mit Abweichungen), Spike 20 `docs/spikes/20-panorama.md` (Spike-Code und
  Vergleichsbilder außerhalb des Repos in `werkzeuge\runs\panorama-spike`)
- Vorlagen im Code: `src/Lumora.Wpf/PhotoMenu/PhotoContextMenuBuilder.cs` (Bearbeiten ▸, Suchen ▸),
  `src/Lumora.Wpf/PhotoMenu/PhotoMenuModels.cs` (`PhotoMenuSource`, `PhotoMenuGestures`), `src/Lumora.Wpf/Gallery/Views/GalleryView.PhotoMenu.cs`,
  `src/Lumora.Wpf/Lightbox/LightboxWindow.PhotoMenu.cs`, `src/Lumora.Services/Albums/IAlbumService.cs` (`AddFilesAsync`),
  `src/Lumora.Services/Operations/FileOperationService.Variants.cs` (`CreateVariantsAsync`),
  `src/Lumora.Services/Background/` (`BackgroundPlanner`, `ForegroundWork`, `ForegroundHold`, `BackgroundCpu`; mit dem
  Nachtrag 0.5.40 `HasWaitingAhead` und `ThumbnailStockService`),
  `src/Lumora.Services/Metadata/FileMetadataProbe.cs`, `src/Lumora.Services/Enhance/PhotoEnhanceService.cs` (Grenzen 64 MP /
  10 000 px), `src/Lumora.Services/Faces/` (Gesichter), `ThumbnailService.IsLocallyAvailable` (Platzhalter)
- Mockups als Designvorlage: `mockups/08-lumora-app.html`, `13-foto-verbessern.html`, `18-galerie-ordnerleiste.html`,
  `26-container-verschieben.html`

## Nachtrag 0.5.44 — Ergebnis von Spike 20 (von Herbert am 2026-11-18 einzeln entschieden, siehe „Abnahme 2026-11-18“)

[Spike 20](../spikes/20-panorama.md) ist gelb: Die eigene Kette erreicht die Geometrie von Photoshop; nach zwei Runden sind
Handy-1, Handy-2 und Drohne-A nahe gleichwertig, Handy-3 (Felsen in 1–3 m) und Drohne-B (Gegenlicht) etwas schlechter. Runde 2
ist nicht unabhängig nachgeprüft; Herberts Urteil über die Vergleichsbilder steht aus. Vorschläge, die Punkt 3, 6 und 15
ändern würden — sie gelten erst mit der Abnahme:

1. **Werkzeug:** eigene Kette auf OpenCV-Bausteinen (Punkt 3, Option 1). Hugin bleibt nur als Ausweg für den Nahbereich
   im Blick, nicht als Baustein für Stufe 1.
2. **RAW:** Die Raw-Bilderweiterung liefert nativ nur 8 bit und hat keine Entwicklungs-Schnittstelle. Für DNG (die DJI-DNG
   sind unkomprimiert, RGGB) eine eigene 16-bit-Entwicklung in `Lumora.Imaging` ohne neues Paket (Weißabgleich der Serie,
   Demosaik, GainMap, ColorMatrix, Lichter-Rekonstruktion, gemeinsame Belichtung); später das DNG-Kameraprofil. Die
   Raw-Bilderweiterung bleibt Rückfall für andere Rohformate. Stufe 3 in Punkt 19 („RAW/DNG über die
   Raw-Bilderweiterung“) wird damit zu „DNG über die eigene Entwicklung“.
3. **Kugel 360°:** Standard-Ausgabe der Drohne als Horizontstreifen (wie Herberts bisherige Panoramen); 2 : 1 mit gefülltem
   Zenit/Nadir als Wahl. Spitze heute 5–6 GB je Drohnen-Kugel.
4. **Hochskalieren** (Punkt 15): nur nach dem Zusammenfügen, gedämpft gemischt (Modellanteil höchstens 60 % nach lokaler
   Schärfe, weiche Bereiche bikubisch), standardmäßig aus, ClearReality als Standardmodell. Nötig ist ein Kachel-Strom ohne
   Gesamtpuffer, weil `EnhanceImage` bei 10 000 px / 64 MP endet; Obergrenze JPEG 65 535 px je Seite (Drohne 2× geht, 4× nicht).
5. **Hilfsprozess:** OpenCV rechnet in einem eigenen Prozess (native Abstürze in OpenCvSharp, Spitzen von 5–6 GB). Die eigene
   DNG-Entwicklung macht ihn WIC-frei; damit entfällt der Grund, aus dem die Alternative „OpenCV in einem Hilfsprozess“
   zurückgestellt war.
6. **Prüfung des Ergebnisses:** feste Startwerte für RANSAC und eine Plausibilitätsprüfung (Restfehler, Nahtgüte,
   Zuschnitthöhe) vor dem Speichern; ein gekippter Lauf wird wiederholt statt gespeichert.

## Abnahme 2026-11-18 — Entscheidungen von Herbert

Herbert hat dieses ADR und Mockup 28 als Grundlage abgenommen und die offenen Punkte sowie die sechs Vorschläge aus dem
Nachtrag 0.5.44 einzeln entschieden. Wo diese Liste vom Text oben oder vom Mockup abweicht, gilt diese Liste; Mockup 28 wird
beim Bau der betroffenen Stufe nachgezogen. Mit „Detail (Claude)“ markiert ist, was Claude zur Umsetzung ergänzt hat.

**Spike 20 und Nachtrag 0.5.44**

1. **Urteil über die Vergleichsbilder:** Die Geometrie reicht, **Farbe und Kontrast müssen besser werden**. Nachgeschärft wird
   in Stufe 1 selbst, ohne eigene Spike-Runde; die Abnahme von Stufe 1 enthält einen Farb- und Kontrastvergleich gegen
   Photoshop an denselben Serien wie Spike 20. Herbert 2026-11-18 nach den Vergleichsbildern: Farben wie Photoshop
   (Farbverstärkung Standard an), einstellbar und abschaltbar.
2. **Werkzeug:** Die eigene Kette auf OpenCV-Bausteinen ist Standard (Punkt 3, Option 1). **Hugin kommt dazu**, als Wahl im
   Fenster („Mit Hugin rechnen“, zum Vergleich, etwa bei Felsen im Nahbereich) — als zweite Umsetzung von `IPanoramaStitcher`
   in Stufe 3. Hugin (GPL) wird nicht eingebunden, sondern als eigenes Programm aufgerufen; es kommt nur über „Modelle &
   Daten“ nach Bestätigung mit SHA-256 auf den Rechner (ADR-0070), nie ins Repo und nie ins portable Paket. Ohne Hugin ist die
   Wahl ausgegraut mit Hinweis.
3. **RAW:** eigene 16-bit-Entwicklung der DNG wie im Nachtrag, Punkt 2; die Raw-Bilderweiterung bleibt Rückfall für andere
   Rohformate. Stufe 3 heißt damit „DNG über die eigene Entwicklung“.
4. **Kugel 360°:** Horizontstreifen und 2 : 1-Rundum-Bild (Zenit/Nadir gefüllt) stehen **gleichrangig zur Wahl im Fenster** —
   Herbert will jedes Mal wählen können; ersetzt Nachtrag, Punkt 3. Detail (Claude): vorausgewählt ist die zuletzt gewählte
   Form, beim ersten Mal der Horizontstreifen; die Vorauswahl steht auch unter Einstellungen › Zusammenfügen.
5. **Hochskalieren:** wie Nachtrag, Punkt 4 — nur nach dem Zusammenfügen, gedämpft (Modellanteil höchstens 60 %),
   standardmäßig aus.
6. **Hilfsprozess:** angenommen (Nachtrag, Punkt 5) — stürzt das Rechnen ab, läuft Lumora weiter und meldet den Fehler.
7. **Prüfung vor dem Speichern:** angenommen (Nachtrag, Punkt 6) — schlechte Ergebnisse werden wiederholt oder gemeldet, nie
   still gespeichert.

**Offene Punkte**

8. **Vorrang der Serien-Erkennung:** 3, vor Prüfsummen (4) und Vorschaubildern auf Vorrat (5) — bestätigt. Der Nachtrag in
   ADR-0074 folgt mit Stufe 2, wenn sich die Nummern im Code ändern.
9. **Bau-Reihenfolge** (Punkt 19) bestätigt; Stufe 3 enthält zusätzlich Hugin (Nr. 2). Neu: **360°-Rundum-Ansicht** als
   eigene Stufe 3b nach Stufe 3 (2 : 1-Kugelpanoramen in der Lightbox mit der Maus drehen). Die Einzelbild-Werkzeuge
   Geraderichten, Perspektive und Himmel kommen nach Stufe 6 (bleiben bei „Foto verbessern“, Punkt 16 und 20).
10. **Schreibweise** „Zusammenfügen…“ ohne Leerzeichen bestätigt (Punkt 1).
11. **Ergebnisgröße:** **volle Auflösung ist Standard** statt 16K (ändert Punkt 6 „Größe“ und die Folge in „Negativ“). Reicht
    `MergeMemoryBudget` nicht oder wäre eine Kante länger als 65 535 px (JPEG-Grenze), nimmt Lumora die größte passende Stufe
    und sagt es im Fenster; JPEG Q92, TIFF 16 bit auf Wunsch. Die Größenwahl mit Speicherprüfung bleibt in Stufe 3.
12. **Bewertung:** Das Ergebnis übernimmt **auch Sterne und Favorit** (ändert Punkt 10 „Tags“). Detail (Claude): die höchste
    Sternezahl der Quellen, Favorit, wenn mindestens eine Quelle Favorit ist; dazu wie bisher die gemeinsamen Tags.
13. **Quellen einklappen** standardmäßig an — bestätigt (Punkt 9).
14. **Serie zeigen statt Fenster** (Klick auf die Marke) — bestätigt. Da die Marke dem farbigen Rahmen weicht (Nr. 20), gilt
    das für die Titelkachel bei „Eine Kachel je Serie“ und für „Serie zeigen“ im Rechtsklick: Bedingung + Serien-Leiste, das
    Fenster öffnet erst der Knopf.
15. **Ablage bei Drohnen-Ordnern:** neben dem ersten Einzelbild, „eine Ebene höher“ als Wahl in den Einstellungen — bestätigt.
16. **Stapel ohne Einzelvorschau** als Ausnahme erlaubt; die Prüfung vor dem Speichern (Nr. 7) läuft trotzdem.
17. **Start aus einer Story** nur über die Lightbox, Ergebnis nicht automatisch in der Story — reicht.
18. **DJI-Ordner außerhalb der Muster:** Aufnahmeart aus den Gimbal-Winkeln, bei Unsicherheit „Automatisch“ ohne
    Ein-Klick-Vorschlag — bestätigt.
19. **„Augen zu“ beim Gruppenfoto:** 2d106det als eigener Eintrag in „Modelle & Daten“, Laden nur nach Bestätigung —
    einverstanden.

**Neu: farbiger Rahmen je Serien-Art** (Herbert, 2026-11-18; ändert Punkt 9 „Kachel-Marke“)

20. Erkannte Serien sind in Galerie, Liste und Ordner-Zeilen **farblich markiert: jede Kachel einer Serie bekommt einen
    Rahmen in der Farbe ihrer Art** — statt der Marke „Serie · n Fotos“ auf dem ersten Foto und des Punkts auf den übrigen.
    Vorschlag der Farben: Panorama blau, Belichtungsreihe orange, Serienbild grün, Fokusreihe violett, Intervall türkis. Art
    und Zahl („Panorama · 26 Fotos“) stehen im Tooltip; „Serie zeigen“, „Serie mit 26 Fotos zusammenfügen…“ und „Keine
    Serie“ im Rechtsklick. Bei „Eine Kachel je Serie“ trägt die Titelkachel denselben Rahmen zum Stapel-Rand und Text. Die
    Ergebnis-Marke „aus n Fotos“ bleibt.
    Detail (Claude): Der Rahmen liegt innen in der Kachel-Vorlage (kein eigenes Automation-Element, Kacheln bleiben Blätter)
    und ist von der Auswahl-Markierung unterscheidbar; die Farben werden in Hell und Dunkel geprüft und auch für
    Farbschwäche unterscheidbar gewählt (Symbol der Art im Tooltip und in der Legende); zusammengefügte Serien zeigen den
    Rahmen gedämpft; das Flyout „Serien“ bekommt eine Legende. Gebaut mit Stufe 2.

**Weiter offen (nicht Teil dieses ADR):** Sicherung der Fotos selbst (Issue #6, ADR-0069) — Herbert entscheidet später.

## Nachtrag 0.5.46 — Bau Stufe 1 Teil A (Claude; Kette, Hilfsprozess, Merge-Dienst, Speichern)

Teil A baut alles außer der Oberfläche; Teil B (Fenster, Rechtsklick, Aktionsleiste, Marke, Lightbox-Zeile, Suchen ▸,
Rauchtest-Schritt) setzt auf die Schnittstellen unten. Entscheidungen beim Bau, wo der Text oben offen war oder abweicht:

1. **Drei Projekte statt einem.** `Lumora.Imaging` (Merge-Dienst, Vorschau-Sitzung, Rezept, Einstellungen, Client des
   Hilfsprozesses; WPF-frei und **ohne** OpenCV), `Lumora.Imaging.Protocol` (Nachrichten, keine Abhängigkeiten) und
   `Lumora.Imaging.Worker` (Exe ohne Fenster, OpenCvSharp4, einzige Stelle mit nativem OpenCV). Lumora.Wpf baut den
   Hilfsprozess mit und kopiert ihn neben Lumora.exe (`CopyImagingWorker`), referenziert ihn aber nicht — `Lumora.deps.json`
   nennt OpenCV nicht (prüft `build/publish.ps1`, das den Hilfsprozess ins portable Paket veröffentlicht).
2. **Dekodieren im Hilfsprozess (Abweichung von Punkt 2, WIC im Wpf-Projekt).** Der Hilfsprozess liest die Quellen selbst über
   WIC (WPF-Bildklassen, gleiche Ausrichtungslogik wie Lumora; JPEG, HEIC, PNG, TIFF), verkleinert schon beim Dekodieren und
   liest Brennweite KB, Kamera und die DJI-Gimbal-Winkel aus dem Kopf. Grund: sonst wanderten Puffer von 26 × 60 MB über die
   Prozessgrenze, und Lumora hielte die volle Auflösung selbst im Speicher — genau die Spitze, die der Hilfsprozess abfangen
   soll. OpenCV allein kann kein HEIC. Die eigene DNG-Entwicklung (Stufe 3) kommt ebenfalls in den Hilfsprozess.
3. **Protokoll:** eine JSON-Zeile je Nachricht mit Kennung `@lumora` über stdin/stdout (fremde Ausgabe nativer Bibliotheken
   wird überlesen, stderr verworfen — sie kann Pfade enthalten). Fortschritt je Schritt, Abbrechen erst höflich (zwischen Stufen,
   Bildern, Bändern), nach 15 s hart; Absturz oder Ende des Prozesses → Fehler des Vorgangs, Stille über 10 min bzw. 2 h je
   Arbeit → Prozess beendet. Schließt Lumora die Leitung, endet der Hilfsprozess. Prüfhaken (Absturz, Hängen) nur mit
   `LUMORA_IMAGING_WORKER_TEST=1`.
4. **OpenCvRuntime-Regeln im Hilfsprozess:** OpenCL aus über die Umgebung beim Start (`OPENCV_OPENCL_RUNTIME=disabled`,
   `OPENCV_OPENCL_CACHE_ENABLE=0` — die C-Laufzeit liest sie nur einmal, OpenCvSharp 4.13 bindet `setUseOpenCL` nicht an), TEMP,
   TMP und `OPENCV_TEMP_PATH` = `TempRoot\merge` des Katalogs (versteckte Sitzung: im Container), Threads zentral (`--threads`,
   „Im Hintergrund weiterrechnen“ stellt per Nachricht auf `BackgroundCpu.MaxThreads`), **ein** schwerer Lauf zur Zeit
   (`ImagingWorkerHost`). `opencv_videoio_ffmpeg` (≈ 27 MB) wird nicht mitkopiert.
5. **`IPanoramaStitcher` als Sitzung:** `OpenSessionAsync` → `EstimateAsync` (einmal) und `ComposeAsync` (beliebig oft) in
   einem Hilfsprozess, der Quellen (≈ 1 600 px) und Ausrichtung hält; `RenderAsync` rechnet volle Auflösung in einem frischen
   Prozess aus dem Rezept (keine zweite Ausrichtung). Ergebnis ist eine JPEG-Datei im Temp-Ordner des Katalogs statt eines
   `PixelBuffer` (Prozessgrenze). Hugin (Stufe 3) wird eine zweite Umsetzung derselben Schnittstelle.
6. **Kette:** Port von Spike 20 Runde 2 ohne DNG-Teile. Neu: fester RANSAC-Startwert je Bildpaar (`theRNG` ist je Thread),
   Brennweite KB über die Bilddiagonale, Brennweite je Bildgröße, Restverzeichnung k1/k2 **nur mit Brennweite aus dem EXIF**
   (ohne sie tauschen Brennweite und Verzeichnung — im Test „blähten“ sich die Bilder auf; Rückfall bei |k| > 0,3).
   Aufnahmearten: Kugel 360° als Horizontstreifen (längstes voll gedecktes Band, höchstens 80° hoch ≈ 4,5 : 1 wie die
   Photoshop-Ergebnisse) oder 2 : 1 mit einfach gefülltem Zenit/Nadir (Spalte fortsetzen, weich verwischen) und GPano;
   Zylinder mit Mercator-Teilung, wenn der Schwenk über ±45° hoch reicht (DJI 21 Bilder, Handy hoch); Perspektive auf das
   mittlere Bild bei waagrechtem Horizont (bei Bildwinkeln nahe 180° abgelehnt mit Hinweis); Vertikal als Zylinder mit
   waagrechter Achse; Nur verschieben als Ähnlichkeit je Bild aus denselben Treffern. Vorschlag: mit Gimbal nach Punkt 6,
   ohne Kamera im EXIF und flach besser erklärt → Nur verschieben, sonst aus Gier-/Neigungsspanne der Bildmitten.
7. **Prüfung vor dem Speichern (Abnahme Nr. 7):** Restfehler (Median > 0,35 % bzw. 90 % > 1,2 % der Bilddiagonale), gekippte
   Kette (über ein Viertel der laut Ausrichtung stark überlappenden Paare ohne Treffer), Zuschnitthöhe (< 0,45 Bildhöhen),
   Zuschnittfläche (< 55 % der gedeckten Fläche), eingebundene Bilder (< ⅔), Nahtgüte (NCC < 0). Der Hilfsprozess probiert
   bei Ausrichtungsproblemen drei feste Startwerte, die Sitzung bei Problemen des Zusammensetzens zweimal drei weitere;
   bleibt es dabei, zeigt die Vorschau die Gründe und Speichern ist gesperrt — auch das Rendern prüft noch einmal.
8. **Farbe und Kontrast (Abnahme Nr. 1):** neuer Tonwert-Angleich nach dem Überblenden: Helligkeitsverteilung (L*) aller
   Quellen als Ziel, glatte, monotone, steigungsbegrenzte Tonkurve (Stärke 0,75), Buntheit folgt der Helligkeit und wird global
   nur angehoben. Grund (gemessen): Blockausgleich und Überblenden gleichen die Automatik-Belichtung an, das Panorama wird
   flacher als seine Quellen. Danach — auf Herberts Wunsch nach den ersten Vergleichsbildern (Abnahme Nr. 1, Nachsatz) — die
   **Farbverstärkung** (`ColorBooster`): Dynamik in LCh (Zusatz fällt mit der Buntheit, halb bei C* 55) plus gleichmäßige
   Sättigung, angewandt im linearen Licht um die Leuchtdichte (L* und damit Kontrast bleiben), Hauttöne (Farbwinkel um 50°)
   mit 45 % der Wirkung, Grau (C* < 1,5) unverändert, Tiefen/Lichter sanft ausgenommen, weiches Knie an der Farbraumgrenze
   statt Abschneiden — mit Abstand (Kanäle bleiben in sRGB 16…251), weil sonst erst das JPEG (Farb-Unterabtastung 4 : 2 : 0)
   die knapp unter die Grenze geschobenen Farben abschneidet (gemessen bei Abstand 0,75: 5,5 % statt 1,8 % abgeschnittene
   Pixel). Stärke 0–150 %, Standard 100 — ein Parametersatz (gleichmäßig +40 %, Dynamik bis +65 %), an beiden Testserien
   gegen Photoshop auf Buntheit und Mittelfarbe kalibriert (verkleinert, Werkzeug `Harness kalibrieren`), nie je Bild. Die
   erste Variante im sRGB um die Luma traf Photoshop in der Mittelfarbe besser, verschob aber die L*-Verteilung (Handy-2
   1,7 → 2,1) — verworfen. JPEG 4 : 4 : 4 nähme das restliche Abschneiden in den Tiefen weg, macht die Datei aber ≈ 30 %
   größer — nicht gewählt (Q92 4 : 2 : 0 wie bisher). Kennzahlen (Werkzeug und Bilder außerhalb des Repos,
   `werkzeuge\runs\stufe1-vergleich`; volle Auflösung, „Stufe 1“ = Standard 100):

   | Serie | Fassung | L* Std (Kontrast) | C* Mittel | ΔE Mittelfarbe zu Photoshop | Abstand L*-Verteilung zu Photoshop | abgeschnitten (Kanal 0/255) |
   |---|---|---|---|---|---|---|
   | Handy-2 | Quellen | 20,7 | 25,9 | 4,5 | 1,4 | 2,29 % |
   | Handy-2 | Spike Runde 2 | 17,6 | 26,7 | 4,9 | 3,5 | 0,39 % |
   | Handy-2 | Stufe 1 ohne Tonwert-Angleich | 17,7 | 26,1 | 6,2 | 3,3 | – |
   | Handy-2 | Stufe 1, Farbverstärkung aus (0) | 19,7 | 26,2 | 6,0 | 1,7 | 1,83 % |
   | Handy-2 | **Stufe 1 Standard (100)** | **19,7** | **34,1** | **4,4** | **1,7** | **2,52 %** |
   | Handy-2 | Photoshop (bearbeitet) | 21,4 | 35,9 | 0 | 0 | 27,05 % |
   | Drohne-360-A | Quellen (eigene DNG-Entwicklung) | 19,6 | 20,1 | 11,4 | 2,4 | 0,13 % |
   | Drohne-360-A | Spike Runde 2 | 19,0 | 22,5 | 4,8 | 3,9 | 0,01 % |
   | Drohne-360-A | Stufe 1 ohne Tonwert-Angleich | 18,3 | 22,5 | 4,6 | 3,6 | – |
   | Drohne-360-A | Stufe 1, Farbverstärkung aus (0) | 19,0 | 21,6 | 3,6 | 1,5 | 0,05 % |
   | Drohne-360-A | **Stufe 1 Standard (100)** | **19,0** | **31,9** | **2,7** | **1,5** | **0,15 %** |
   | Drohne-360-A | Photoshop (bearbeitet) | 20,2 | 31,7 | 0 | 0 | 23,16 % |

   Ergebnis: Buntheit 95 % bzw. 101 % von Photoshop, Mittelfarbe näher an Photoshop als ohne Verstärkung und als Runde 2,
   L*-Verteilung unverändert. Abgeschnitten wird im Bild selbst nichts; nach dem JPEG liegen die Anteile auf der Höhe der
   Quellen (der Rest entsteht in gesättigten Tiefen durch die Farb-Unterabtastung). Photoshop ist zusätzlich kühler (b* −22
   bzw. −12) — Weißabgleich bleibt „Foto verbessern“. Laufzeit und Speicherspitze (Herberts PC, Release, Hilfsprozess):
   Handy-2 (25 Fotos) ausrichten 20,5 s / 1,43 GB, Vorschau 3,6 s, volle Auflösung 77 MP 42,9 s / 4,4 GB; Drohne-360-A
   (26 Fotos) ausrichten 13,0 s / 1,69 GB, Vorschau 4,8 s, volle Auflösung 169 MP (Horizontstreifen 27 182 × 6 200)
   78,9 s / 5,5 GB. Neu tonen in der Vorschau-Sitzung ohne Ausrichten und Zusammensetzen.
9. **Größe (Abnahme Nr. 11):** volle Auflösung; der Hilfsprozess wählt die größte passende Stufe (1 · 0,9 · 0,8 · … · 0,1),
   wenn das Budget (freier Arbeitsspeicher − 1,5 GB, Schätzung 1,25 × (Quellen + Leinwand × 13,4 B) + 0,3 GB, an Spike 20
   geeicht) oder die JPEG-Kante überschritten wäre, und meldet `size-reduced:memory` bzw. `size-reduced:jpeg-edge`. Grenze
   **65 500 px** statt 65 535: libjpeg in OpenCV schreibt nicht mehr (`JPEG_MAX_DIMENSION`).
10. **RAW in der Auswahl (Stufe 1):** ein RAW mit JPEG-Geschwister im selben Ordner wird durch dieses ersetzt (Hinweis), sonst
    nicht eingebunden (Hinweis „RAW/DNG kommt mit Stufe 3“). Grund: WIC liefert DNG nur als 960 × 640-Vorschau bzw. in 8 bit;
    eine eingebettete Vorschau neben Vollbildern ergäbe ein unbrauchbares Panorama.
11. **Metadaten:** `MergeMetadataPicker` (Services) wählt Zeit, Ort, Kamera und Bewertung einmal für Datei und Katalog.
    `MergeExifWriter` schreibt den EXIF-Block der Zeitquelle (JPEG) mit Ausrichtung 1, **ohne IFD1** (sonst zeigte das
    eingebettete Vorschaubild das erste Einzelbild) und mit den Maßen des Ergebnisses; das GPS-Verzeichnis kommt **ganz** von
    der Ortsquelle (jeder Container, Byte-Reihenfolge angeglichen), sonst Breite/Länge des Katalogs; ist die Zeitquelle kein
    JPEG, entsteht ein neuer Block (Kamera, Aufnahmezeit, Zeitversatz, GPS). XMP: `CreatorTool` Lumora, Verfahren,
    Quellenzahl, GPano bei 2 : 1. Fehlt einer Quelle Zeit/Ort im Katalog (bis eben OneDrive-Platzhalter), liest der Dienst sie
    aus der jetzt lokalen Datei.
12. **`FileLinkUndo` 6/7 und `MergedPhotoUndo`:** Papierkorb des Ergebnisses sichert je Quelle eine Zeile (Id-Folge =
    Position) und die ganze `MergedPhotos`-Zeile (Verfahren, Aufnahmeart, Rezept, Serie, Batch) in der neuen Tabelle
    `MergedPhotoUndo` (Schlüssel `FileOperationId`, Kaskade mit der Operation — die Migration bleibt bei CREATE TABLE, weil
    `FileLinkUndo` keine Spalte dafür hat); die Rückkehr legt `MergedPhotos` daraus neu an und hängt die noch vorhandenen
    Quellen in alter Reihenfolge an. Papierkorb einer Quelle sichert die Verknüpfung, die Rückkehr hängt die Quelle hinten an.
    Beim Rückgängig des CreateMerged-Batches gehen die Verknüpfungen bewusst mit (Ergebnis weg). „Neu aufbauen“ trägt die Ziele
    gesicherter Datei-Verknüpfungen (`FileLinkUndo` 4–7, auch Fassungen) mit und schreibt sie auf die neuen FileIds um; ohne
    Gegenstück verfällt die Sicherung (sonst zeigte sie auf eine fremde Datei). Ins Ergebnis zählen nur die eingebundenen
    Quellen: ausgelassene (`Dropped`) stehen im Rezept, aber nicht in `MergedPhotoSources`, nicht in der Quellenzahl und nicht
    in der Wahl von Zeit, Ort, Kamera und Tags. Eine vorläufige OneDrive-Zeit im Katalog weicht der frisch gelesenen.
13. **Schnittstellen für Teil B:** `IMergeService` (`GetAvailabilityAsync`, `AnalyzeAsync`, `OpenPreviewSession`,
    `Load/SaveSettingsAsync`), `IMergePreviewSession` (`StartAsync`, `UpdateAsync`, `Estimate`, `SaveAsync`,
    `ContinueInBackground`, `Cancel`, `ProgressChanged`, `Current`, `Analysis`), `IMergedPhotoStore` (Services: Marken,
    Quellen, Ergebnisse einer Quelle, Lightbox-Info), `MergeSavedMessage`, `ActivityKind.Merge`,
    `ActivityAction.ShowResult(FileIds)`. Farbverstärkung: `MergeOptions.ColorBoost` (Prozent 0–150, null = zuletzt gewählt),
    `MergeSettings.ColorBoost` (Einstellung `merge.colorBoost`, erstes Mal 100), `IMergeSettingsStore.RememberColorBoostAsync`,
    Rezept-Feld `colorBoost`. Schließen der Sitzung bricht eine laufende Vorschau ab; ein laufendes Speichern rechnet zu Ende.

## Nachtrag 0.5.47 — Bau Stufe 1 Teil B (Claude; Fenster, Menüs, Marke, Lightbox, Einstellungen, Fix Zuschnitt)

Teil B baut die Oberfläche auf den Schnittstellen aus Teil A (Nachtrag 0.5.46 Nr. 13). Entscheidungen beim Bau, wo der Text
oben offen war oder abweicht:

1. **Fix Zuschnitt „Gerade Kanten“.** Ursache der hellen Flecken links und rechts an der unteren Kante (Handy-Schwenk): der
   Zuschnitt aus Spike 20 dehnte die Deckungsmaske um 3 % der Höhe, schloss sie mit 5 × 5 und füllte die so gewonnenen Ränder
   per Inpaint (¼ Maßstab, weich hochgerechnet); beim Horizontstreifen galten Zeilen mit 97 % Deckung als voll. Jetzt kommt das
   Rechteck aus der **echten Deckungsmaske nach dem Überblenden** (ohne Schließen, ohne Dehnen) abzüglich eines Sicherheitsrands
   von 0,05 % der kurzen Seite (mindestens 2 px; beim 360°-Streifen links/rechts übergreifend): größtes Rechteck auf voll
   gedeckten Blöcken (≤ 1/8 verkleinert), danach pixelgenau nachgezogen, bis kein ungedecktes Pixel mehr darin liegt;
   Horizontstreifen nur aus voll gedeckten Zeilen; nichts wird gefüllt. Bleibt nichts übrig, zeigt die Vorschau ungeschnitten und
   die Prüfung meldet „zu wenig Bildhöhe“. Neues Maß `QualityCheck.UncoveredPixels` (ungedeckte Pixel im Zuschnitt vor jedem
   Füllen; „Gerade Kanten“ = 0). Tests (synthetisch): welliger Schwenk mit Roll- und Neigungsfehlern — „Lücken füllen“ > 1 000
   ungedeckte Pixel, „Gerade Kanten“ 0 und kein schwarzes Pixel an den vier Kanten; Kanten-Nachziehen mit Ecke, Kerbe und Loch
   (ein Loch im Inneren kostet nur den Streifen um dieses Loch, verstreute Löcher werden einzeln abgeschnitten);
   Horizontstreifen der Kugel 0. Nachgerechnet mit dem Harness (volle Auflösung, Kennzahlen außerhalb des Repos in
   `werkzeuge\runs\stufe1-vergleich`, alter Stand unter `vor-fix-0.5.46`; Ecken vergrößert geprüft):

   | Serie | Größe vorher → nachher | ungedeckt im Zuschnitt | L* Std | C* Mittel | ΔE zu Photoshop (Standard / aus) |
   |---|---|---|---|---|---|
   | Handy-2 | 14 102 × 5 462 → 13 892 × 5 069 (70 MP) | 0 | 19,7 | 34,0 | 4,4 / 6,1 |
   | Drohne-360-A | 27 182 × 6 200 → 27 182 × 6 172 (168 MP) | 0 | 19,0 | 31,8 | 2,8 / 3,7 |

   Farbe und Kontrast bleiben praktisch gleich (vorher 19,7 / 34,1 / 4,4 bzw. 19,0 / 31,9 / 2,7); Handy-2 verliert die gefüllten
   Ränder (≈ 7 % Höhe), die Drohne 28 Zeilen.
2. **Bühne mit Zuschnitt-Rahmen und schraffierten Lücken.** Bei „Gerade Kanten“ schreibt der Hilfsprozess zur Vorschau
   zusätzlich das ungeschnittene Panorama (Lücken grau schraffiert) und die Lage des Zuschnitts (`ComposeRequest.FramePath`,
   `ComposeResult.Frame`, `MergePreview.Frame`); die Bühne zeigt es abgedunkelt mit Rahmen und legt die getönte Vorschau in den
   Zuschnitt — so wirkt der Regler „Farbe kräftiger“ sofort, der Rahmen bleibt beim Neu-Tonen. „Ungeschnitten“ zeigt die
   Lücken in der Vorschau schraffiert; gespeichert wird nie mit Schraffur. Zoom/Verschieben über das `ZoomPanControl` der
   Lightbox.
3. **Fenster** (`Wpf/Merge/MergeWindow`, `MergeViewModel`): eines je Sitzung, nicht modal, Owner das Hauptfenster (überlebt die
   Lightbox); ein neuer Start ersetzt ein offenes Fenster, solange es nicht speichert. Haken im Filmstreifen starten nach kurzer
   Pause eine neue Vorschau-Sitzung (neu ausrichten; bis dahin ist Speichern gesperrt); Aufnahmeart, Kugel-Form, Zuschnitt und Belichtung setzen in derselben
   Sitzung neu zusammen; der Regler tont nur neu (`UpdateAsync` mit gleicher Geometrie) und merkt die Stärke sofort
   (`SaveSettingsAsync`), die Kugel-Form ebenso. Schließen während des Speicherns wirkt wie „Im Hintergrund weiterrechnen“.
   Rückgängig in der Fertig-Ansicht führt zurück zur Vorschau (nochmals speichern geht).
4. **„Warum dieser Vorschlag“** in Stufe 1 ohne Klassifizierer (der kommt mit Stufe 2): Belege aus der Auswahl (Zahl,
   Zeitspanne, Kamera) und nach der Vorschau aus der Ausrichtung (eingebunden, vorgeschlagene Aufnahmeart, Gimbal, geschätzte
   Brennweite, Photometrie).
5. **Größe:** volle Auflösung als Standard; ist sie nicht machbar, steht sie ausgegraut mit Grund und Zahl, darunter die größte
   passende Stufe (aus `IMergePreviewSession.Estimate`). Keine Größenwahl, Quelle immer JPEG (Stufe 3); Hochskalieren
   ausgegraut „kommt später“.
6. **Start-Wege:** „Bearbeiten ▸“ direkt nach „… verbessern…“: „Zusammenfügen…“ bzw. „n Fotos zusammenfügen…“ in Kachel,
   Listenzeile und Lightbox; Aktionsleiste ab 2 gewählten. Gesperrt mit Grund im Tooltip bei gemischten Bibliotheken, nur
   Videos/Archiv-Einträgen/fehlenden Dateien, fehlendem Rechen-Prozess (bekannt nach dem ersten Start — die Prüfung startet
   einen Hilfsprozess und läuft deshalb nicht beim App-Start) und während ein Speichern läuft. „Serie mit n Fotos…“ kommt mit
   Stufe 2. Die Lightbox bekommt das Album der Galerie über `ILightboxService.SetAlbumContext` vor `Open` (nur die Galerie setzt
   es; aus Story oder Orte geöffnet ohne Album).
7. **Ergebnis-Marke** „Panorama · aus n Fotos“ als Knopf über der Endung (über „2 Fassungen“), je Seite gebündelt
   (`IMergedPhotoStore.GetMarksAsync`), nach `MergeSavedMessage` nachgetragen; Tooltip nennt nicht mehr vorhandene Quellen.
8. **Lightbox:** eigene Zeile unter dem Bild (eigene Zeile des Fensters statt im Overlay: kollidiert nicht mit dem
   OneDrive-Hinweis und der Video-Leiste), Info-Abschnitt „Zusammengefügt“ (Verfahren, Aufnahmeart samt Form, Zuschnitt, Farbe
   kräftiger, Quelle, Quellen davon nicht mehr vorhanden, erstellt mit). „Quellen zeigen“ öffnet Ergebnis und Quellen ab dem
   ersten Einzelbild, „Neu berechnen…“ das Fenster mit den noch vorhandenen Quellen und den Optionen aus dem Rezept.
9. **Suchen ▸** „Quellen“ (Bedingung „Quellen von …“, Ergebnis eingeschlossen) bzw. „Zusammengefügtes Ergebnis“ (Bedingung
   „zusammengefügt aus …“). **Aktivität:** Knopf „Öffnen“/„Ergebnisse zeigen“ in Liste und Meldung
   (`IActivityNavigator.ShowFiles`; ein Ergebnis öffnet mit seinen Quellen).
10. **Einstellungen › Zusammenfügen** (Reiter nach „Verbessern“, `NavigationTags.SettingsMerge`): Farbe kräftiger, Kugel-
    Vorauswahl, Ablage (neben dem ersten Einzelbild | Unterordner; Drohnen-Ordner eine Ebene höher), Namenszusatz,
    JPEG-Qualität, Tags und Sterne/Favorit, Arbeitsspeicher, Zustand des Rechen-Prozesses; Serien, Stapel, RAW/TIFF und Hugin als
    „kommt später“.
11. **Versteckte Sitzung / OneDrive:** Vorschau, Rahmen und Ergebnis liegen im Temp-Ordner des Katalogs (Container) und werden
    ohne Dateisperre in den Speicher geladen; „Im Explorer zeigen“ ist gesperrt. Platzhalter: Rückfrage „Herunterladen und
    fortfahren“ / „Ohne diese Fotos“ / Abbrechen (schließt das Fenster); Filmstreifen-Vorschaubilder von Platzhaltern nur aus dem
    Cache.
12. **Abweichungen vom Mockup 28** (nachgezogen in den Ansichten 4, 5, 11, 14, 15): keine Wahl JPEG/RAW (Stufe 3), kein Schalter
    „Horizont gerade“ (Wellenkorrektur immer an), keine Überlagerungen „Nähte“/„Raster“ (die Vorschau hat keine Nahtdaten) —
    stattdessen der Schalter „Zuschnitt und Lücken“; Filmstreifen ohne Rollen („R2 · 45°“), nur Uhrzeit bzw. Abstand zum
    gestarteten Foto; kein Knopf „Neues Zusammenfügen“ in der Fertig-Ansicht.
13. **Abnahme-Läufe Stufe 1 (Punkt 19):** Handy-Schwenk (Handy-2, 25 Fotos) ergibt Vorschau und Panorama (oben). Für den
    9-Bilder-Weitwinkel (3 × 3) und den Vertikal-Schwenk gibt es in Spike 20 keine Quellen (dort nur Handy-1 bis -3 und die
    Drohnen-Kugeln A/B; „nicht gemessen: 3 × 3, Vertikal“) — dieser Abnahme-Lauf steht aus. Rauchtest-Schritt
    `SmokeScenario.Merge.cs` mit zur Laufzeit gezeichneten, überlappenden Bildern (keine externen Assets).

## Nachtrag 0.5.48 — Befunde der Prüfung (Claude; Entscheidungen beim Beheben)

Eine unabhängige Code-Prüfung von Stufe 1 fand 19 Befunde und zwei unsichere Stellen; behoben in 0.5.48 (Liste im CHANGELOG).
Entscheidungen, wo der Text oben offen war oder sich ändert:

1. **Sitzungsende wartet auf ein Speichern.** Zusperren, Wechsel normal ↔ versteckt, Verschieben des Containers und Beenden
   schließen die Dienste der Sitzung bzw. hängen den Container aus — ein Rechen-Prozess mit offenen Quellen und Arbeitsordner im
   Container darf dabei nicht weiterlaufen, und das fertige Ergebnis darf nicht still verloren gehen. Speichert
   „Zusammenfügen“ (auch nach „Im Hintergrund weiterrechnen“ ohne Fenster): **automatisches Zusperren verschiebt sich** (wie bei
   einem laufenden Scan), **von Hand fragt Lumora „Warten / Abbrechen und …“** (`MergeSessionGuard` über `IDialogService`;
   „Zurück“ lässt die Sitzung offen); Beenden aus dem Infobereich fragt ebenso, das Hintergrund-Ende wartet still. Danach
   beendet `MergeService.DisposeAsync` alle Sitzungen — auch ein Speichern — und wartet, bis ihre Hilfsprozesse weg sind,
   **bevor** die Dienste entsorgt werden bzw. ausgehängt wird. Schließen nur des Fensters rechnet weiterhin zu Ende (Punkt 12).
2. **Optionen gehören zur gezeigten Vorschau.** `IMergePreviewSession.Options` ändert sich erst mit einer fertigen Vorschau;
   gespeichert wird genau diese (Optionen, Aufnahmeart, Ausrichtung — auch im Rezept). Ein abgebrochenes Umstellen sperrt
   „Speichern“, bis die Vorschau wieder zu den Einstellungen passt; neu gerechnet wird nach einem Abbruch nur durch eine
   Änderung oder den Knopf „Vorschau rechnen“, nie von selbst.
3. **Farbprofile:** Quellen mit eingebettetem Nicht-sRGB-Profil (Display P3, Adobe RGB …) rechnet der Hilfsprozess beim Lesen
   per WIC nach sRGB um; sRGB-Profile und Quellen ohne Profil bleiben unverändert. Das Ergebnis trägt kein Profil und
   `ColorSpace` = 1 (sRGB) im EXIF.
4. **Ort:** maßgeblich ist der Katalog-Ort der Ortsquelle. Rang aus Herkunft **und** Genauigkeit (ergänzt Punkt 10): echtes GPS
   aus der Datei (genau) vor in Lumora gesetztem bzw. übernommenem Ort (gleich welche Genauigkeit die Zeile noch nennt — „Ort
   setzen…“ lässt sie stehen) und unbewertetem GPS, das vor geschätztem. Das ganze GPS-Verzeichnis der Datei (Höhe, GPS-Zeit)
   wird nur übernommen, wenn die Datei genau diesen Ort trägt; sonst (in Lumora gesetzt, nur im Katalog verschoben,
   XMP-Begleitdatei) entsteht es aus dem Katalog-Ort (Breite/Länge). Frisch gelesene Orte berücksichtigen wie der Katalog die
   XMP-Begleitdatei.
5. **Zeitversatz:** `OffsetTimeOriginal` nur, wenn die Zeitquelle selbst einen nennt (`ExifTimeOffset` bzw. frisch gelesen) —
   nie die Zeitzone dieses PCs.
6. **XMP-Namensraum** der Lumora-Felder neutral: `urn:lumora:merge:1.0` (bis 0.5.47 eine Adresse mit Kontonamen).
7. **Rückgängig und Verknüpfungen** (ändert Nachtrag 0.5.46 Nr. 12 „gehen bewusst mit“): Rückgängig eines Ergebnisses bzw. einer
   Fassung legt nur die Datei dieses Vorgangs in den Papierkorb (FileId, Pfad, Größe und Änderungszeit müssen passen — ein
   späteres Ergebnis am frei gewordenen Namen bleibt) und sichert ihre Verknüpfungen zur Operation: holt jemand die Datei aus dem
   Papierkorb zurück, kommen sie mit. Datei-Verknüpfungen (`FileLinkUndo` 4–7) zu einer Datei, die selbst noch fehlt, bleiben
   offen; kehrt eine Datei mit neuer Id zurück, werden offene Verknüpfungen auf sie umgeschrieben und nachgeholt — die
   Reihenfolge der Rückkehr ist egal. Der Abzug der Katalogzeile (Ordner in den Papierkorb, Fehlende entfernen, Aus dem Katalog
   entfernen/Ausschließen, Doppelte aufräumen) nimmt die Quellen eines Ergebnisses mit (Enkel an `MergedPhotos.FileId`).
8. **Vorauswahl:** das Fenster merkt nur die eigenen Schlüssel (Farbe kräftiger, Kugel-Form), nie die übrigen Einstellungen;
   „Neu berechnen…“ ändert die Vorauswahl erst, wenn der Benutzer den Regler bewegt bzw. speichert.
9. **Hilfsprozess:** die Thread-Zahl erreicht OpenCV nur zwischen zwei Arbeiten (`cv::setNumThreads` baut den Thread-Pool ohne
   Sperre neu); „Im Hintergrund weiterrechnen“ wirkt sofort auf die eigenen parallelen Abschnitte und senkt die
   Prozess-Priorität. Abstürze: `SetErrorMode` (kein Fehlerbericht-Dialog), verwaltete Ausnahme ohne Fänger → sofort
   `TerminateProcess`, keine Absturz-Abbilder der .NET-Laufzeit (Umgebung des Kindprozesses). **Restrisiko:** ein nativer
   Absturz in OpenCV beendet die .NET-Laufzeit per Fast-Fail; ein eigener Filter kommt dabei nicht zum Zug (gemessen, daher
   nicht eingebaut). Der Prozess endet ohne Dialog sofort, die Windows-Fehlerberichterstattung kann aber einen Bericht außerhalb
   des Containers ablegen (PLAN Kap. 15) — ohne Registry- oder Systemeinstellung nicht abschaltbar.
10. **Verfügbarkeit:** gemerkt wird nur „Programmdatei fehlt“ bzw. „OpenCV geladen“; ein einmaliger Startfehler wird beim
    nächsten Versuch neu geprüft (`MergeAvailability.Transient`) und sperrt das Menü nicht — das Fenster nennt den Grund.

## Nachtrag 0.5.50 — Handy-Schwenk mit zwei Reihen (Claude; Befund aus Herberts erstem Test)

**Fall:** Handy-Schwenk, zwei Reihen, jede eine volle Drehung, 54 Hochformat-Fotos (12 MP im 16 : 9-Format, EXIF-Drehung,
Brennweite 26 mm KB), freihändig in knapp zwei Minuten; untere Reihe Boden und Horizont, obere Reihe überwiegend Himmel
(Merkmale nur in einem schmalen Streifen am unteren Rand, dazu Wolken und Sonne). 0.5.49 schlug „Zylinder“ vor, ergab
≈ 19 500 × 4 700 px und bestand die Prüfung; im Bild war die Bergkette in einer Hälfte stufenweise versetzt bzw. doppelt, der
Himmel nahm über die Hälfte ein, der Boden wirkte gestreckt. Belegt mit einer Werkbank außerhalb des Repos
(`werkzeuge\runs\handy54`): echter Hilfsprozess wie im Fenster, dazu eine **unabhängige Prüfung** — eigene SIFT-Treffer aller
1 431 Bildpaare, Homographie je Paar (RANSAC), dann der Transferfehler, den die Kameras der Ausrichtung an diesen Treffern
machen.

**Ursachen**

1. **Paar-Auswahl ohne Gimbal ab 31 Bildern:** nur Nachbarn in Aufnahmereihenfolge (Abstand ≤ 4, über das Ende). Von 257 echten
   Überlappungen wurden **149 nie abgeglichen** — die Nachbarreihe (bis auf die Übergänge zwischen den Reihen und über das Ende)
   und der Schluss jeder Runde. Die obere Reihe hing als lange Kette nur an ihren Enden; ihre Paare liegen in einem schmalen
   Streifen (Rollen kaum bestimmt). Ergebnis: Die Paare zwischen den Reihen passten nicht — Median über alle echten Paare
   45,5 px, schlechtestes Paar 326 px (7,0 % der Bilddiagonale), 128 Paare über 1 %. Derselbe Fehler steckte in der
   Spike-Serie Handy-3 (46 Fotos, ebenfalls zwei Reihen, 113 von 197 Überlappungen nie abgeglichen, 54,7 px / 283 px) — Spike 20
   hatte ihn als „Parallaxe-Streifen an einer Naht“ gedeutet.
2. **Die Prüfung sah nur, was abgeglichen war:** Restfehler über die verwendeten Paare (Median 3,4 px — die Kette war in sich
   stimmig), „gekippt“ zählte nie abgeglichene Paare nicht mit, Nahtgüte als Median über alle Nähte (0,09 > 0).
3. **Vorschlag:** volle Drehung → Kugel erst ab ±60°; das Bild reichte +57°/−39° → „Zylinder“ in Mercator-Teilung (über ±45°):
   oben bis zum Faktor 1,8 gestreckt, 62 % der Bildhöhe Himmel.
4. **Nicht die Ursache:** Brennweite und Hochformat. Die EXIF-Drehung wird angewandt (Kameras 2 268 × 4 032); die 26 mm KB beziehen
   sich auf den 4 : 3-Sensor — über die 16 : 9-Diagonale wären es 2 780 px, die Schätzung aus den Homographien (3 110 px) liegt
   innerhalb ±25 % und gilt (= 26,7 mm KB auf dem vollen Sensor). Merkmalsarme Himmelsbilder: keines war ohne Treffer; sie lagen
   falsch, weil ihre Nachbarreihe fehlte.

**Entscheidungen**

1. **Alle überlappenden Paare** (ohne Gimbal): bis 30 Bilder wie bisher alle Paare; darüber wie bisher die Nachbarn in
   Aufnahmereihenfolge (Abstand ≤ 4) plus jedes Paar, das ein **grober Vorabgleich** verbindet (je Bild die 300 stärksten
   Merkmale, Verhältnistest 0,8, Homographie mit ≥ 8 Inliern; ≈ 1 ms je Paar). Danach **Lückenschluss**: Paare, die laut
   Ausrichtung ≥ 15 % überlappen und nie abgeglichen wurden, werden abgeglichen und mit ausgeglichen (bis zwei Runden; neue Paare
   ziehen die Geometrie erst ohne Ausreißer-Suche zurecht; im Fall hier 34 Paare). So schließt sich die Runde bei 360°, und die Reihen hängen überall
   zusammen — auch bei drei und mehr Reihen. Der Bündelausgleich nimmt je Paar wie bisher ≈ 300 Beobachtungen, ab 120 Paaren
   weniger (höchstens 36 000); der Abgleich rechnet mit bis zu zwölf Threads statt höchstens sechs.
2. **Auslassen statt falsch einbauen** (ohne Gimbal; mit Gimbal setzen die Winkel ein wie bisher): Ein Bild mit weniger als
   20 Treffern in stimmigen Paaren (z. B. nur Himmel) oder mit mindestens zwei widersprüchlichen Paaren bzw. laut Lage stark
   überlappenden Nachbarn ohne Treffer, die die stimmigen überwiegen, wird **nicht eingebunden** (`AlignmentSpec.Unplaced`,
   Marke „nicht eingebunden“ im Filmstreifen, Warnung „n Foto(s) ließen sich nicht sicher einsetzen …“), danach wird neu
   ausgeglichen; hielte ein ausgelassenes Bild zwei Teile zusammen, bleibt der größere. Fiele dabei außer dem Bild mehr als ein
   Zehntel weg, bleibt es drin — dann meldet die Prüfung es, statt dass ein halbes Panorama verschwindet. Die Regel „sitzt
   falsch“ der Prüfung (Punkt 3) lässt ein Bild hier immer aus; die Prüfung meldet es nur, wenn das nicht ging.
3. **Prüfung je Paar** (`AlignmentCheck`; schärft Abnahme Nr. 7): Treffer-Stichproben aller abgeglichenen Paare (bis 40 je Paar,
   volle Auflösung) und der Transferfehler mit genau den Kameras der Vorschau. Ein Paar ist **widersprüchlich** ab 4 % der
   Bilddiagonale bei ≥ 20 Treffern; ein Bild **sitzt falsch** bei ≥ 2 widersprüchlichen Paaren, die die übrigen nicht
   unterbieten → Problem `misplaced` („Einzelne Fotos sitzen an falscher Stelle …“), Speichern gesperrt, Wiederholung mit
   anderem Startwert wie bei „gekippt“. Ein einzelnes Fehlpaar zwischen sonst stimmigen Bildern (Zufallstreffer, synthetisch und
   bei Handy-2 gesehen) zählt nicht; Nachbarpaare mit Parallaxe im Nahbereich (Boden, Felsen in 1–3 m: bis ≈ 3 %) gelten als
   stimmig; Paare mit großem Fehler, aber unter 20 Treffern zählen weder als Beleg noch als Stütze. Fehlen über ein Drittel der
   Fotos überwiegend, weil sie sich nicht sicher einsetzen ließen, heißt der Grund `images-unplaced` statt `images-dropped`. Das
   Rendern aus dem Rezept prüft den Paar-Fehler nicht erneut (das Rezept trägt keine Stichproben) — gespeichert wird nur eine
   geprüfte Vorschau. Neue Kennzahlen in `QualityCheck`: `WorstPairPercent`, `WorstSeamNcc`, `UnplacedImages`. Die
   **schlechteste Naht** wird gemessen, sperrt aber
   nicht: Auch gute Ergebnisse haben Nähte im Himmel mit NCC um 0 (Handy-2 0,12, der neue Fall 0,01–0,10, der alte
   −0,05/−0,07) — sie trennt nicht; der Paar-Fehler trennt (alt 5–7 %, neu höchstens 3 %, Grenze 4 %).
4. **Vorschlag:** volle Drehung → **Kugel 360°** (Streifen bzw. 2 : 1 nach der gemerkten Wahl); Zylinder nur bei einer Reihe
   innerhalb ±45°. Reihen = Bildmitten nach Neigung, neue Reihe ab einer Lücke über max(10°, ⅙ Bildhöhe) — die beiden Reihen
   liegen hier nur ≈ 20° auseinander. „Warum dieser Vorschlag“ nennt den Grund (Hinweis-Code `suggest:…`, z. B. „volle Drehung
   (360°) in zwei Reihen — deshalb Kugel 360°“).
5. **Zylinder von Hand:** Höhe auf ±55° begrenzt (Mercator dort schon 1,7-fach gestreckt), Hinweis „… für mehr Höhe
   „Kugel 360°“ wählen“, sobald der Zuschnitt die Grenze erreicht oder ein Foto ganz jenseits davon liegt (es fehlt dann).
6. **Horizontstreifen:** wie bisher höchstens 80° hoch und oben beginnend; läge der Horizont darin unter der Mitte (steil nach
   oben geneigte zweite Reihe), rückt das Fenster nach unten, bis er bei 42 % liegt. Die Drohnen-Streifen bleiben gleich. Im Fall
   hier ist das voll gedeckte Band nur ≈ 77° hoch und bleibt ganz; dass der Himmel gut die Hälfte einnimmt, ist jetzt der
   Aufnahmewinkel (obere Reihe ≈ +20°), keine Streckung mehr.
7. **Entgeisterung reißt keine Lücke** (Befund beim Nachmessen, Fehler seit 0.5.46): Die Verschiebung der Entgeisterung schob
   Proben am Bildrand aus dem Bild; die Deckung bekam bei voller Auflösung kleine Löcher (hier 9 × 35 px am Boden), und „Gerade
   Kanten“ schnitt den Streifen um 570 Zeilen kürzer als die Vorschau versprach (19 644 × 3 848 statt × 4 415; ohne Entgeisterung
   × 4 415). Jetzt bleibt gedeckt, was ohne Verschiebung gedeckt ist — die Probe wird an den Bildrand geklemmt (`Warper`).

**Messwerte** (Herberts PC, Release, Hilfsprozess; ausrichten wie im Fenster, volle Auflösung aus dem Rezept wie „Als neue Datei
speichern“, Farbe Standard; Bilder, `vergleich.jpg` und `kennzahlen.json` außerhalb des Repos in `werkzeuge\runs\handy54`;
„unabhängig“ = eigene Treffer aller Paare, Median je Paar):

| Serie | Stand | Vorschlag | unabhängig: Median über Paare / schlechtestes Paar / Paare > 1 % | Prüfung | Ergebnis volle Auflösung (Zeit / Spitze) | Nahtgüte |
|---|---|---|---|---|---|---|
| Zwei Reihen, 54 Fotos | 0.5.49 | Zylinder | 45,5 px / 326 px (7,0 %) / 128 | bestanden (Regel 0.5.50: 15 Bilder falsch platziert → gesperrt) | Zylinder 19 543 × 3 872 (152 s / 4,7 GB); Streifen 19 543 × 4 227 (130 s / 4,0 GB); 2 : 1 19 543 × 9 772 (286 s / 5,7 GB) | 0,12 |
| Zwei Reihen, 54 Fotos | 0.5.50 | Kugel 360°, „zwei Reihen“ | 6,3 px / 67 px (1,4 %, Boden-Parallaxe) / 3 | bestanden, schlechtestes Paar 1,2 % | Streifen 19 644 × 4 415 (149 s / 4,0 GB); Zylinder 19 644 × 4 904 (180 s / 4,7 GB); 2 : 1 19 644 × 9 822 (267 s / 6,0 GB) | 0,68 |
| Handy-3 (46, zwei Reihen) | 0.5.49 → 0.5.50 | Zylinder → Kugel 360°, „zwei Reihen“ | 54,7 → 4,0 px / 283 → 127 px (2,7 %, Felsen) / 104 → 6 | bestanden → bestanden (Regel 0.5.50 alt: 7 Bilder falsch) | nur Vorschau: 19 649 × 4 729 → 19 661 × 4 447 | 0,09 → 0,63 (Vorschau) |
| Handy-2 (25) | 0.5.49 → 0.5.50 | Zylinder („Schwenk ≈ 259°“) | 5,7 px / ein Zufallspaar / 2 — unverändert | bestanden (schlechtestes Paar 3,0 %) | 13 892 × 5 069, gleiche Prüfung; 60 Pixel (0,0001 %) weichen um mehr als 8 ab (Entgeisterung am Rand); 55 → 43 s, Spitze 3,3 → 4,1 GB (schwankt je Lauf, 0.5.47: 4,2 GB) | 0,71 |
| Drohne-360-A (26) | 0.5.49 → 0.5.50 | Kugel 360° (Gimbal) | 3,1 px / 33 px / 0 — unverändert | bestanden | 27 182 × 6 172, kein Pixel weicht um mehr als 8 ab; 101 → 84 s / 5,5 → 5,4 GB | 0,88 |
| Handy-1 (11, zwei Reihen quer) | 0.5.49 → 0.5.50 | Zylinder („Schwenk ≈ 180°“) | 4,9 px / 118 px / 2 — unverändert | bestanden (2,5 %) | nur Vorschau: 8 630 × 2 662, gleich | 0,47 |

Ausrichten direkt hintereinander gemessen: zwei Reihen 20 → 30 s (mehr Paare, Lückenschluss; Spitze 1,7 → 1,6 GB), Handy-2
22 → 18 s (Abgleich mit bis zu zwölf Threads). Vor dem Fix Nr. 7 waren Handy-2 und Drohne Byte für Byte gleich. Farbe und
Kontrast: Handy-2 und Drohne unverändert (L* Std 19,7 bzw. 19,0, C* 34,0 bzw. 31,8); der neue Fall als Streifen L* Std
16,8 → 18,2, C* 39,2 → 39,7. Beim 2 : 1-Bild füllt Stufe 1 den Nadir wie bisher nur einfach (Spalte fortsetzen); beim Handy
fehlt unter −55° Bild, dort sind Streifen sichtbar — die bessere Füllung (Inpainting, Punkt 6) steht weiter aus.

**Tests** (`TwoRowPanoramaTests`, Generator `SyntheticScene` mit merkmalsarmem Himmel): zwei Reihen (14 + 18 Hochformat-Bilder,
freihändig ±2°) plus zwei Bilder in den leeren Himmel — jedes eingebundene Bild sitzt auf < 0,75° genau, die beiden leeren
werden ausgelassen, Vorschlag Kugel 360° mit „full-turn:2“, Zylinder von Hand begrenzt; ein um 6° verschobenes Bild der oberen
Reihe meldet die Prüfung als `misplaced` (nur dieses Bild), unverfälscht besteht sie. Gegen die Kette von 0.5.49 sind beide rot:
Vorschlag „Zylinder“; das verschobene Bild besteht die alte Prüfung (Nahtgüte 0,99, Zuschnitt 1,09 Bildhöhen). Die synthetische
Szene driftet mit der alten Paar-Auswahl nicht (≤ 0,16° — saubere Treffer ohne Parallaxe); den Geometriefehler belegt der echte
Fall oben. Regeln der Prüfung (Fehlpaar, schwache Paare, Parallaxe bis ≈ 3 %) als reine Logik; `StraightCropTests`: die
Entgeisterung macht kein gedecktes Pixel ungedeckt (gegen 0.5.49 rot: 7 071 Löcher). Dazu Texte (`MergeBuildingBlocksTests`) und
das Fenster (`MergeUiTests`: Begründung in „Warum dieser Vorschlag“, Marke „nicht eingebunden“, Warnung).

## Nachtrag 0.5.52 — Bau Stufe 2 Teil A (Claude; Erkennung, Schema, Hintergrund, Dienste für Teil B)

Teil A baut alles außer der Oberfläche; Teil B (Galerie-Rahmen je Art, Chip und Flyout, Serien-Leiste, Ein-Klick, Menüs,
Stapel-Dialog, Einstellungs-Seite, Rauchtest-Schritt) setzt auf die Schnittstellen unten (Nr. 14). Entscheidungen beim Bau, wo der
Text oben offen war oder abweicht:

1. **Ort.** `src/Lumora.Imaging/Series/`: `SeriesDetector` (Stufe A, rein), `SeriesClassifier` (Arten, Sicherheit, rein),
   `DjiPanoramaFolderRule` und `PanoramaLayoutGuesser` (`PanoramaRules.cs`, rein), `SeriesReconciler` (rein),
   `WorkerThumbnailOverlapProbe` (Stufe C über den Hilfsprozess), `SeriesCatalog` (rohe SQL), `SeriesIndexService` (Hintergrund),
   `SeriesService` + `SeriesSql` (Abfragen und Aktionen), `SeriesBatchMerge` (Stapel), `SeriesSettingsStore` (`series.*`);
   Registrierung `AddSeries()` in `AddImaging()`, Start in `App.xaml.cs` mit den übrigen Hintergrund-Diensten. Der Dateikopf-Leser
   (`CaptureDetailsReader`) liegt in `Services/Metadata`, weil ihn der gemeinsame `FileMetadataProbe` nutzt; das ORB der Stufe C im
   Hilfsprozess (`Lumora.Imaging.Worker/Series/OverlapJob.cs`, Nachricht `overlap`/`overlapped`, Protokoll-Version 2).
2. **Stufe A wie gebaut.** Je Ordner und Kamera (EXIF „Hersteller Modell“ aus dem Katalog, nie XMP) nach Aufnahmezeit: DJI-Ordner
   immer Kandidat, dann Intervalle, dann enge Läufe nach Punkt 4. Ergänzt bzw. abweichend:
   - **DJI-Kamera:** Herberts Drohne meldet im EXIF „Hasselblad L1D-20c“, nicht „DJI“ (gemessen) — als Drohne gelten „DJI …“, die
     Hasselblad-Kameras „Hasselblad L…“ und jede Datei mit gelesenem DJI-Gimbal; ohne bekannte Kamera (Platzhalter, noch nicht
     gelesen) reicht der Ordnername, solange im Ordner keine andere Kamera bekannt ist.
   - **Ohne Kamera keine Zeitläufe** (außer DJI-Ordnern): gemessen sonst Dutzende Bilder derselben Sekunde ohne EXIF als
     „Serienbild“ (Bildschirmfotos, Messenger, Exporte). Was ohne Kamera zusammengehört, geht über die freie Auswahl.
   - **Intervall** erst ab 2 s Abstand und **ohne Drift:** jede Aufnahme höchstens ±max(10 %, 1 s) neben der Geraden über den
     Abschnitt — die Sekunden-Genauigkeit des Katalogs verlangt die Sekunde Spielraum, und ohne Drift-Prüfung galten Handserien mit
     wechselnden Lücken (2–4 s) als Zeitraffer (gemessen: drei Handy-Schwenks).
   - **RAW-Geschwister** eines JPEG zählen nicht doppelt; **breite Dateien** (≥ 2 : 1 bzw. ≥ 1,5 × die Median-Pixel der übrigen,
     Letzteres nur gegen Nicht-RAW — bei DNG kennt der Katalog nur die Vorschau 960 × 640) sind keine Quelle, sondern Kandidat für
     ein schon vorhandenes Ergebnis.
   - **Kopien** derselben Drohnen-Aufnahme (gleiche Sekunde, Gimbal-Stellung und Belichtungszeit) zählen einmal (gemessen: ein
     Ordner mit 42 = 21 Aufnahmen und 21 umbenannte Kopien).
   - **Ordner-Signatur** zusätzlich zu Anzahl, größter FileId, jüngster Änderung und Erkenner-Version: Zahl und Summe der
     Aufnahmezeiten, Zahl der bekannten Kameras und die Erkennungs-Einstellungen — sonst sähe die Erkennung die nach dem Einlesen
     nachgetragenen Daten bzw. geänderte Regeln nicht. Der gespeicherte Stand trägt `|o{n}` (Kandidaten nicht lokal); solche Ordner
     prüft der erste Lauf jeder Sitzung neu, `CloudFilesChangedMessage` (lokal geworden) erzwingt ihren Ordner sofort.
3. **Stufe B.** `CaptureDetails` aus demselben Öffnen wie Datum, Orte und Genauigkeit (`FileMetadata.Capture`): EXIF-IFD
   (Belichtung, Blende, ISO, Korrektur, `ExposureMode`, Brennweite KB, `SubjectDistance`, SubSec) und XMP — im JPEG aus dem eigenen
   APP1-Segment, im DNG aus TIFF-Tag 700 (Attribut- und Element-Schreibweise). Nur Kandidaten, nur lokale Dateien: vorher die
   Attribute (`CloudFiles`, Offline/RecallOnOpen/RecallOnDataAccess = nie öffnen), Wurzeln ohne Verbindung ohne Dateizugriff.
   `FileCaptureDetails` gilt, solange `SourceModifiedAtUtc` = `Files.ModifiedAtUtc`; auch „nichts gefunden“ wird gespeichert, eine
   gerade nicht lesbare Datei (gesperrt, Fehler) nicht — ein späterer Durchgang liest sie noch einmal.
4. **Stufe C.** ORB (500 Merkmale) auf den 400-px-Vorschaubildern des Katalog-Caches, verkleinert auf 480 px, Verhältnistest 0,8,
   Ähnlichkeitsabbildung B → A per RANSAC mit festem Startwert → Überlappung, Verschiebung (in Bildbreiten), Maßstab, Drehung. Fehlt
   ein Vorschaubild, erzeugt es `CreateStockAsync` (nur lokal). Ein Hilfsprozess je Durchgang mit zwei Threads und niedriger
   Priorität, kein schwerer Lauf (blockiert kein Zusammenfügen). Ohne Hilfsprozess (Paket unvollständig) arbeitet die Erkennung
   ohne Stufe C weiter. Platzhalter bleiben ohne Stufe C, auch wenn ihr Shell-Vorschaubild im Cache liegt.
5. **Arten wie gebaut** (Punkt 4): DJI + Gimbal 0,95 (Aufnahmeart aus Gier-/Neigungs-Spanne; **ergänzt:** Gier ≥ 300° ohne Nadir =
   Kugel, wie das Fenster seit 0.5.50); DJI ohne Gimbal nach Bildzahl 0,8, andere Zahl „Automatisch“ 0,6 (kein Ein-Klick,
   Abnahme Nr. 18); Panorama-Belichtungsreihe (Zyklus 3/5/7 gleicher Stellungen) 0,9. Aus der Hand: Überlappung 15–70 % und ≥ 70 %
   der Paare mit Verschiebung ≥ 0,1 Bildbreite → Panorama 0,6–0,8 (nach Einheitlichkeit der Richtung), Aufnahmeart aus dem
   Bildwinkel (Brennweite KB über die Diagonale 43,27 mm, Seitenverhältnis des Vorschaubilds) plus Summe der Verschiebungen;
   Überlappung ≥ 85 % ohne Verschiebung → Serienbild 0,8 (Lücke ≤ 2 s, mit SubSec genau, sonst knapp eine Sekunde Spielraum; gleiche
   Belichtung und Brennweite); Zoom (Maßstab ±10 %) bzw. geprüft ohne Überlappung → keine Serie; ohne Bildprüfung nur das sichere
   Serienbild mit 0,6 (unter der Marken-Schwelle). Vorschlag Serienbild: ≥ 2 Gesichter je Foto → Gruppenfoto, ISO ≥ 800 →
   Entrauschen, ≥ 5 Fotos über ≥ 10 s → Leute entfernen, sonst Entrauschen. Belichtungsreihe: alle `ExposureMode` 2 (0,9) oder
   Stufen ≥ 0,7 EV (Helligkeit = log2 Zeit + log2 ISO/100 − 2 log2 Blende, sonst Korrektur; 0,8), 2–9 Fotos, Rollen „ev:+1.0“.
   Fokusreihe: gleichsinnig wandernder Fokusabstand ≥ 20 % bei gleicher Belichtung (0,75). Intervall 0,8. Fotos nur in OneDrive
   bzw. nicht erreichbar: Grund `online-only:n` bzw. `unreachable:n` und 0,1 weniger; DJI-Ordner bleiben mindestens 0,5 (immer
   Kandidat). Gründe als Codes (`SeriesReasons`), nie Namen oder Pfade.
6. **„Zusammengefügt“ abgeleitet (Abweichung):** ein Ergebnis mit dieser `SeriesId` **oder mindestens die Hälfte** der Fotos (statt
   „alle Quellen“) als Quellen eines Ergebnisses — ein Panorama, das zwei Fotos nicht einbinden konnte, zählt sonst nicht (die
   ausgelassenen stehen nicht in `MergedPhotoSources`). Gleiche Hälfte-Regel wie der Abgleich.
7. **Vorhandene Ergebnisse** nur für Panoramen: Datei derselben Kamera derselben Bibliothek, Aufnahmezeit in [erstes − 2 s;
   letztes + 2 s], noch kein Ergebnis, keine Fassung, keine Quelle einer Serie, breit nach Nr. 2 → `MergedPhotos` (Tools
   „extern“, Rezept `{}`, Batch 0, Aufnahmeart des Vorschlags) mit allen Fotos der Serie als Quellen; mehrere je Serie möglich
   (gemessen: 81 Dateien, meist mehrere Fassungen derselben Photoshop-Panoramen; danach gelten 54 Serien als zusammengefügt).
   Pixel allein reichen nur, wenn die Maße kein Sensor-Format der Kamera sind (höchstens zwei andere Bilder derselben Kamera mit
   genau diesen Maßen — eine hochauflösende Aufnahme in derselben Minute ist kein Ergebnis). Die Ergebnis-Marke und das
   Einklappen der Quellen gelten damit auch für diese Dateien.
8. **Abgleich und Zustand** wie Punkt 4: größte erkannte Serie zuerst, ein Foto gehört höchstens einer erkannten Serie; nicht mehr
   erkannte Serien verschwinden, außer sie sind verworfen oder von Hand angepasst (hinzugefügt oder herausgenommen; dann bleiben ihre
   noch im Ordner liegenden Fotos ohne die, die jetzt eine erkannte Serie trägt); Fotos, die den Ordner verlassen haben, fallen
   heraus, „fehlt“-markierte zählen als im Ordner (ihre Handarbeit bleibt bis zur Rückkehr). „Zur Serie hinzufügen“ nur aus dem
   Ordner der Serie (eine Serie bleibt in einem Ordner). Titelbild überall gleich: das früheste nicht herausgenommene Foto.
9. **Hintergrund** (ADR-0074 Nachtrag 0.5.52): Vorrang 3, Abgabe nach jedem Ordner (`HasWaitingAhead`), zusätzlich Abgabestellen
   mitten im Ordner alle 16 Dateiköpfe und vor jeder Bildprüfung (bei Vorrang des Benutzers warten, bei Pause Ordner abbrechen);
   Dateiköpfe mit niedriger Thread-Priorität. Auslöser: Einlesen, Datei-Änderungen, Aufnahmedatum, Genauigkeit (Kamera), lokal
   gewordene Platzhalter; erster Durchgang 45 s nach dem Start, Auslöser sammeln sich 3 s. Je Ordner eine Schreib-Transaktion
   (Aufnahmeangaben, Serien, Fotos, vorhandene Ergebnisse, Stand); ein scheiternder Ordner wird beim nächsten Durchgang wiederholt.
10. **Pflege bei Datei-Operationen:** Kaskaden (Datei → Fotos und Aufnahmeangaben, Ordner → Serien und Stand, Bibliothek → Serien);
    Papierkorb sichert nur die Handarbeit (`FileLinkKind` 8 = hinzugefügt, 9 = herausgenommen, Ziel = Serie), die Rückkehr hängt
    sie an, wenn die Serie noch besteht und die Datei in ihrem Ordner liegt; erkannte Fotos ordnet die nächste Erkennung zu. Der
    Abzug von „Ordner in den Papierkorb“ (ADR-0065) trägt die Serien des Ordners mit (Rückgängig bringt sie mit Id und Zustand
    zurück, die Fotos kommen mit den Datei-Abzügen). `CatalogRowSnapshot` nimmt `PhotoSeriesItems` und `FileCaptureDetails` als
    Kaskaden-Kinder ohnehin mit. „Neu aufbauen“: `UserDataCarryOver.Series` trägt Serien mit Benutzerzustand (gesehen, verworfen,
    Origin 1/2, Ziel einer Sicherung 8/9) samt aller ihrer Fotos über die Pfade mit, neue Ids hinter den alten; dazu
    `MergedPhotos.SeriesId` und die Ziele der Sicherungen 8/9; erkannte Serien ohne Benutzerzustand rechnet die Erkennung neu.
11. **Stapel** (`SeriesBatchMerge`, Abnahme Nr. 16): je Serie eine Vorschau-Sitzung mit dem Vorschlag (`MergeRequest.Quiet` = keine
    eigenen Einträge, `Background` = ohne Vorrang, halbe Kerne), Prüfung wie immer, nicht bestanden → übersprungen mit Grund;
    jedes Ergebnis ein eigener Batch, Serie vorher neu geprüft (zusammengefügt/verworfen → übersprungen); EIN Vorgang
    „Zusammenfügen · i / n“ mit Pause, Abbrechen, „Ergebnisse zeigen“ und „Rückgängig“ für alle Batches. „Nebenbei“ wartet **vor**
    jeder Serie, solange der Benutzer auf ein Rechnen wartet; ein laufendes Zusammenfügen unterbricht es nicht (offen). Bei einem
    unerwarteten Fehler endet der Vorgang als Fehler — „Rückgängig“ für die schon gespeicherten bleibt. Grobe Dauer 3,5 s je Foto,
    nebenbei doppelt.
12. **Einstellungen** (`ISeriesSettingsStore`, je Katalog): `series.enabled` (an), `series.kinds` (leer = alle, `none` = keine), `series.burstGap`
    (2 s), `series.panoramaGap` (15 s), `series.minPhotos` (3), `series.showDismissed` (aus), `series.collapseSources` (an,
    Abnahme Nr. 13), `series.stackBackgroundFrom` (3). Erkennungs-Regeln stehen in der Ordner-Signatur — eine Änderung erkennt
    neu, der Benutzerzustand bleibt.
13. **Versteckte Bibliothek:** Serien, Aufnahmeangaben und Stand im Katalog des Containers; der Hilfsprozess der Bildprüfung
    arbeitet im Temp-Ordner des Katalogs, liest nur dessen Vorschaubild-Cache und schreibt nichts (Test: nichts im Temp-Ordner
    des Benutzers); das Protokoll nennt nur Zahlen und Ordner-Ids.
14. **Schnittstellen für Teil B:**
    - `ISeriesService`: `GetMarksAsync(fileIds)` → `SeriesMark` je Datei (Art, Aufnahmeart, Zahl, Titelbild, Zustand,
      zusammengefügt, `IsOffered` ≥ 0,7 und nicht verworfen — Rahmenfarbe, Tooltip „Panorama · 26 Fotos“); `ListAsync(SeriesQuery)`
      (Bereich Bibliothek/Ordner mit Unterordnern, Arten, Zustand Neu | Offen | Alle | Zusammengefügt | Verworfene, Mindest-Sicherheit)
      → `SeriesSummary` (Art, Vorschlag, Sicherheit, Zahl, Zeitspanne, Kamera, Gründe, Titelbild, Signatur, Zustand, Ergebnisse,
      `OnlineOnlyCount`, `CanQuickMerge`); `GetAsync`, `GetItemsAsync` (auch herausgenommene für „Serie anpassen“),
      `GetSameSeriesAsync` („Suchen ▸ Gleiche Serie“), `GetOverviewAsync` (Flyout: je Art, Panoramen je Aufnahmeart, neu/offen/
      zusammengefügt/verworfen, Ordner nicht lokal, Stand der Erkennung), `CountNewAsync` (Chip), `GetCollapsedSourcesAsync`
      (Quellen einklappen, Ergebnis im Bereich), `MarkSeenAsync`, `DismissAsync`, `RestoreAsync`, `ExcludeItemsAsync`,
      `AddItemsAsync`, `CreateMergeRequestAsync(seriesId, background)` (Ein-Klick → `IMergeService.OpenPreviewSession`),
      `Load/SaveSettingsAsync`, `RedetectAsync` („Serien neu erkennen“).
    - `SeriesSql`: `Merged`, `Offered`, `MemberOf`, `CollapsedSource`, `IsCover`, `SubfolderPrefix` — dieselben Regeln als
      SQL-Bausteine für `GalleryPageSource.Series.cs` (Filter, „eine Kachel je Serie“, Einklappen in der Seitenabfrage).
    - `ISeriesBatchMerge`: `PlanAsync` (Gruppen, Fotos, OneDrive, Dauer, Vorschlag „nebenbei“), `RunAsync(SeriesBatchRequest)`
      (Aufnahmeart je Serie umstellbar, OneDrive laden ja/nein), `Pause`/`Resume`, `IsRunning`.
    - `ISeriesIndexService` (`Status`, `RequestPass`, `RunPassAsync` → `SeriesPassReport`), Nachrichten `SeriesChangedMessage`
      (Detected | State | Items | ExistingResult) und `SeriesIndexStatusMessage`; `ActivityKind.Series`.
15. **Abnahme-Messung** (nur lesend: Kopie von Herberts Katalog außerhalb des Repos, eigener Arbeitsordner, Fotos nur gelesen, wenn
    lokal; Werkbank und Bericht in `werkzeuge\runs\stufe2-erkennung`, keine Namen). Der Katalog enthält 13 387 Fotos in 230 Ordnern,
    darunter **38** DJI-Ordner (alle DNG, alle lokal); die übrigen der 110 Ordner aus dem Kontext stehen nicht in diesem Katalog:

    | Aufnahmeart | Soll (110 Ordner) | Ist (38 Ordner dieses Katalogs) | Sicherheit |
    |---|---|---|---|
    | Kugel 360° (26 Bilder) | 48 | 15 / 15 | 0,95 (Gimbal) |
    | Zylinder (21 Bilder) | 43 | 15 / 15 | 0,95 |
    | Perspektive (9 Bilder) | 6 | 1 / 1 | 0,95 |
    | Vertikal (3 Bilder) | 3 | 3 / 3 | 0,95 |
    | andere Bildzahl → nach Gimbal | 10 | 4 / 4: 22 → Zylinder (eine breite DNG ohne Gimbal ist das Drohnen-Panorama), 4 → Vertikal (2×), 42 → Zylinder (21 Kopien) | 0,95 |

    Ohne Platzhalter im Katalog (0 von 13 387) war „kein Platzhalter angefasst“ nur über die Attribute messbar: vor und nach dem Lauf
    an allen 13 387 Fotos unverändert; das Nie-Öffnen belegt der Test mit Offline-Attribut. Laufzeit (Herberts PC, Release, eigener
    Prozess wie in Lumora, ohne Vorschaubild-Erzeugung): erster Lauf (kalter Datei-Cache, vor den Abgabestellen im Ordner)
    85,5 s, mit dem Endstand 38,1 s für alle 13 387 Fotos (CPU 12,4 s, Spitze 130 MB, Hilfsprozess 74 MB), 5 713 Dateiköpfe,
    4 174 Bildpaare; mit nachgestelltem Vorrang (alle 2 s für 0,8 s „Lightbox“) 54,4 s; längste Strecke ohne Rückfrage beim
    Planer 0,7–0,8 s (frühere Läufe bis 1,0 s); zweiter Lauf 0 Ordner. Erkannt: 97 Panoramen (92 angeboten, darunter der
    Zwei-Reihen-Schwenk aus 0.5.50 als Kugel 360°), 215 Serienbilder, 7 Belichtungsreihen; 81 schon vorhandene Ergebnisse
    zugeordnet, 54 Serien gelten als zusammengefügt.
16. **Tests:** `SeriesRulesTests` (Stufe A, DJI-Muster mit/ohne Gimbal, Platzhalter, Kopien, Panorama-Belichtungsreihe, Handserie
    Schwenk/Stand/Zoom, Belichtungsreihe, Abgleich, Signatur, Kreisbogen), `SeriesIndexServiceTests` (echter Katalog: DJI mit Gimbal
    als DNG und ohne als JPEG, Platzhalter nie geöffnet, Ordnergrenze, vorhandenes Ergebnis, inkrementell, Zustand über „neu
    erkennen“, Abfragen und Aktionen für Teil B, Vorrang im Planer), `ImageCheckTests` (ORB im echten Hilfsprozess, auch versteckt),
    `SeriesBatchMergeTests` (Stapel mit echtem Zusammenfügen, Rückgängig); in `Lumora.Tests`: `CaptureDetailsReaderTests`,
    `SeriesCatalogTests` (Kaskaden, Papierkorb/Rückkehr 8/9, Ordner-Papierkorb mit Rückgängig, „Neu aufbauen“), Planer-Vorrang,
    `SeriesActivityTests`.
17. **Offen:** die Oberfläche (Teil B); eine falsch zugeordnete eigene Ergebnis-Datei lässt sich noch nicht lösen; der Stapel
    „nebenbei“ unterbricht ein laufendes Zusammenfügen nicht; Stufe C misst nur Nachbarpaare (ein Schwenk mit Rückweg zählt doppelt —
    das Fenster rechnet ohnehin aus der echten Ausrichtung); Mockup 28 bleibt bis Teil B unverändert.

## Nachtrag 0.5.53 — Bau Stufe 2 Teil B (Claude; Oberfläche der Serien)

Teil B baut die Oberfläche auf den Schnittstellen aus Teil A (Nachtrag 0.5.52 Nr. 14). Entscheidungen beim Bau, wo der Text oben
offen war oder abweicht:

1. **Rahmen je Art** (Abnahme Nr. 20; ersetzt Marke und Punkt aus Punkt 9): ein schlankes Zeichen-Element `SeriesFrameVisual`
   (`Wpf/SeriesUi/`) innen im Bildbereich der Kachel — kein Steuerelement, kein eigener Automation-Peer, kein Treffer-Test; die
   Kachel bleibt ein Blatt (`GalleryListBoxItem`), Art und Zahl stehen zusätzlich in ihrem Hilfetext. Die Auswahl bleibt der
   2-px-Akzent-Rahmen außen um die ganze Kachel, der Serien-Rahmen liegt 3 px innen — beide sind gleichzeitig zu sehen.
   - **Farbe und Strichart** je Art (Farbschwäche): Panorama blau durchgezogen, Belichtungsreihe orange lang gestrichelt,
     Serienbild grün gepunktet, Fokusreihe violett Strich-Punkt, Intervall türkis kurz gestrichelt, Panorama-Belichtungsreihe blau
     Strich-Punkt-Punkt, verworfen grau gepunktet. Je eine helle und dunkle Farbe in `SeriesColorDictionary` (App-Ressourcen, folgt
     dem Theme wie `LumoraBrandDictionary`); Symbol der Art im Tooltip, in der Legende des Flyouts und in den Einstellungen.
   - **Regel** (`SeriesFrame.For`): angeboten (≥ 0,7, nicht verworfen) → Rahmen; zusammengefügt → gedämpft (durchscheinender Stift,
     keine eigene Zeichen-Ebene); „Keine Serie“ ohne Rahmen, mit „Verworfene Serien zeigen“ grau gepunktet; 0,5–0,7 ohne Rahmen
     (nur Vorschlag im Fenster); in „Serie anpassen“ herausgenommene Fotos ohne Rahmen und gedimmt.
   - **Wo:** Kacheln, Collage, Listenansicht (um das Mini-Vorschaubild) und Ansicht „Ordner“ (je Zeile eine Abfrage). Daten je Seite
     gebündelt über `GetMarksAsync` (eine Abfrage je Seite), mit Background-Priorität an den UI-Thread; Stifte werden geteilt
     (eingefroren, je Art/Farbe/Stärke/Dämpfung einmal), damit recycelte Kacheln beim Scrollen nichts neu anlegen.
2. **Chip „Serien · n neu“ mit Flyout** (`SeriesFilterDropDown`, Zeile „Inhalt“ neben „Doppelte“; Zähler aus `CountNewAsync`,
   Zahlen aus `GetOverviewAsync`): Arten als Haken mit Zahl, Legende (Muster + „blau, durchgezogen“), Panoramen je Aufnahmeart als
   Zeile darunter (kein eigener Filter je Aufnahmeart in Stufe 2), Zustand Neu | Offen | Alle | Zusammengefügt | Verworfene,
   „Eine Kachel je Serie“ (Standard an), Stand der Erkennung, Ordner nur in OneDrive, Stapel „Alle n sichtbaren zusammenfügen…“
   (Zahl = sichtbare Serien mit Ein-Klick, noch nicht zusammengefügt). Jede Änderung im Flyout setzt den Filter; keine Art angehakt
   heißt keine Serie (nicht „alle“). Rechtsbündig am
   Chip (er steht weit rechts). Der Filter ist `GalleryFilterState.Series` (`GallerySeriesFilter`, zählt in `ActiveCount`), in „Es
   gilt“ als „Serien: Panoramen, offen · eine Kachel je Serie“.
3. **Abfragen** (`GalleryPageSource.Series.cs`): Mitglieder bzw. Titelbilder über **nicht korrelierte** Unterabfragen
   (`SeriesSql.MemberIds`, `CoverIds` — neu; `MemberOf`/`IsCover` aus Teil A liefen je Datei über die Serien-Tabelle, ohne Index auf
   `CoverFileId`); geöffnete Serie `f.Id IN (Fotos der Serie)` über den Primärschlüssel, beim Anpassen samt herausgenommenen.
   „Zusammengefügt“ bleibt abgeleitet (`SeriesSql.Merged`).
4. **Eine Kachel je Serie:** Titelbild = `CoverFileId` (erstes nicht herausgenommenes Foto) mit Rahmen, Marke „Panorama · Kugel 360° ·
   26 Fotos“ (Klick = Serie zeigen), „neu“ und beim Darüberfahren dem Ein-Klick-Knopf; Doppelklick/Enter zeigt die Serie (Abnahme
   Nr. 14). **Abweichungen:** kein Stapel-Rand (Rahmen und Marke reichen); nach dem Zusammenfügen bleibt das erste Foto das
   Titelbild (Rahmen gedämpft), nicht das Ergebnis — das Ergebnis liegt oft in einem anderen Ordner, und die Seitenabfrage bliebe so
   einfach. Mehrere gewählte Titelkacheln: „n Serien zusammenfügen…“ in der Aktionsleiste (Stapel).
5. **Serien-Leiste** (`SeriesBar`, über der Galerie; `GallerySeriesViewModel`): Art im Rahmen-Muster, Titel, Zeitspanne, Kamera,
   Sicherheit in Worten, Gründe als Chips (Texte aus den Codes, `SeriesTexts.Reasons`), Knöpfe in eigener Zeile (bricht um):
   Ein-Klick mit Pfeil (Aufnahmearten „Vorschlag“/„passt“, nicht gebaute „kommt später“, „Alle Verfahren im Fenster…“), Alle
   auswählen, Serie anpassen, Keine Serie bzw. Wieder als Serie zeigen, × (zurück zum Filter davor). Beim Öffnen „gesehen“.
   **Abweichung:** keine Probe-Vorschau (Stufe 3). **Ein-Klick** = `CreateMergeRequestAsync` → bestehendes Fenster mit Serie,
   Verfahren und Aufnahmeart (Vorschau startet sofort, mit Vorrang; aus einem eigenen Album „auch ins Album“).
6. **Anpassen** (Abweichung von Mockup 28 Ansicht 3, Haken je Kachel): über die **Auswahl** — „Ausgewählte herausnehmen“ /
   „Wieder aufnehmen“ in einer Hinweisleiste; herausgenommene bleiben gedimmt sichtbar. Grund: Kacheln bleiben Automation-Blätter
   ohne weiteren Knopf, die Auswahl (Maus, Umschalt, Strg+A) gibt es schon. „Zur Serie hinzufügen ▸“ im Rechtsklick listet die
   Serien des Ordners des Fotos (eine Serie bleibt in einem Ordner). „Keine Serie“ im Rechtsklick und in der Leiste; „Wieder als
   Serie zeigen“ in der Leiste (Flyout › Verworfene) und im Rechtsklick eines verworfenen Fotos.
7. **Rechtsklick und Suchen:** `PhotoMenuHost` bekommt `Series` (Marke des Ziels aus der Seite, ohne Abfrage), `MergeSeries`,
   `ShowSeries`, `DismissSeries`, `RestoreSeries`, `FillAddToSeries`; bei einem Foto einer angebotenen Serie ersetzt „Serie mit n
   Fotos zusammenfügen…“ den Eintrag „Zusammenfügen…“. „Suchen ▸ Gleiche Serie“ (`GetSameSeriesAsync`) steht in der Gruppe mit
   „Quellen“ / „Zusammengefügtes Ergebnis“. Nur in Galerie und Liste — die Lightbox bekommt die Serien-Einträge nicht (offen).
8. **Quellen einklappen** (Abnahme Nr. 13, Standard an): `GalleryQuery.CollapseMergedSources` →
   `f.Id NOT IN (SeriesSql.CollapsedSourceIds(…))` (neu, nicht korreliert) im Ordnerteil; Ergebnis im Bereich = im gezeigten
   Ordner(-Teilbaum) bzw. in den Bibliotheken des Bereichs, nicht fehlend. Nur, wenn `MergedPhotoSources` überhaupt Zeilen hat
   (sonst unveränderter Abfrageplan, getestet); nie neben dem Filter „Serien“, einer geöffneten Serie oder einer Suche nach Dateien
   („Suchen ▸ Quellen“ zeigt die Quellen weiter). Gilt auch für vorhandene Ergebnisse „extern“. Schaltbar in Einstellungen ›
   Zusammenfügen › Ergebnis.
9. **Stapel** (`SeriesBatchDialogWindow` + `SeriesBatchDialogViewModel`, `AppFluentWindow`, modal; `SeriesBatchStarter`): Gruppen aus
   `PlanAsync` mit umstellbarer Aufnahmeart je Gruppe (ohne sicheren Vorschlag steht „Automatisch“ zur Wahl und ist gewählt; an den
   Dienst gehen nur umgestellte Gruppen) (`SeriesBatchGroup.SeriesIds` neu, damit die Umstellung die Serien der Gruppe
   kennt), Fotozahl und Zeit „mit Vorrang“/„nebenbei“, Hinweis „ohne Einzelvorschau“ (die Prüfung läuft), Fotos nur in OneDrive mit
   Haken „herunterladen“ (Standard aus), Nebenbei | Mit Vorrang (Vorschlag aus `stackBackgroundFrom`, gezählt ohne die übersprungenen Serien). Volle Auflösung (Stufe 1).
   Der Lauf ist der Vorgang aus Teil A (Pause, Abbrechen, Ergebnisse zeigen, Rückgängig für alle).
10. **Stapel weicht auch mitten im Ausrichten** (offener Punkt aus Teil A, gelöst): „nebenbei“ prüft während der Vorschau-Sitzung alle
    250 ms, ob der Benutzer auf ein Rechnen wartet (`IForegroundWork`); dann bricht das Ausrichten ab, der Stapel wartet („wartet —
    Vorrang für …“) und beginnt **dieselbe** Serie neu. Das Speichern selbst wird nie unterbrochen — so entsteht weder ein halbes noch
    ein doppeltes Ergebnis. Getestet mit einer Vorschau-Sitzung, die bis zum Abbruch rechnet (`SeriesBatchYieldTests`).
11. **Falsch zugeordnete eigene Ergebnis-Datei** (offener Punkt aus Teil A): **bleibt offen.** Ohne gemerkte Ablehnung (eine neue
    Tabelle oder Spalte, also Schema) ordnete die nächste Erkennung die Datei wieder zu; ein Lösen nur bis zur nächsten Erkennung
    wäre irreführend. Vorschlag für eine spätere Stufe: `MergedPhotos.Tools = "extern-abgelehnt"` behalten statt löschen.
12. **Einstellungen › Zusammenfügen** (`SeriesSettingsViewModel`, Karte „Serien erkennen“ nach „Panorama“): an/aus, Arten mit
    Rahmen-Muster, Zeitlücken Serienbild/Panorama, mindestens n Fotos, Verworfene zeigen, Stand (Zahlen je Art, zusammengefügt,
    Ordner nicht lokal) und „Serien neu erkennen“; „Quellen einklappen“ in „Ergebnis“, „Stapel nebenbei ab“ in „Größe und Rechnen“.
    Gespeichert nach kurzer Pause; danach `SeriesSettingsChangedMessage` (neu in `Services/Messaging`) — die Galerie liest
    „Quellen einklappen“ und „Verworfene zeigen“ neu.
13. **Platzhalter-Hinweis** (Mockup 28 Ansicht 16): `SeriesMark.OnlineOnly` (neu, aus dem Grund „online-only:n“) im Tooltip der
    Kachel; Serien-Leiste mit Hinweis „n von m Fotos liegen nur in OneDrive — Lumora lädt nichts von selbst herunter“; Stapel mit
    Haken. Nirgends wird ein Download ausgelöst — erst das Fenster fragt wie in Stufe 1.
14. **Versteckte Bibliothek:** alles läuft über die Dienste der Sitzung (Katalog im Container); keine neuen Dateien außerhalb, die
    Einstellungen `series.*` gehören dem Katalog der Sitzung.
15. **Rauchtest** (`SmokeScenario.Series.cs`, vor „Versteckte Bibliothek“): synthetische Serie aus drei zur Laufzeit gezeichneten
    Fotos im Ordner `100_0001` (ohne EXIF — der Ordnername reicht, Bildzahl 3 → Vertikal, 0,8), ein Durchgang der Erkennung, Chip und
    Flyout (Bildschirmfoto), eine Kachel je Serie, Serie zeigen mit Leiste und Rahmen (hell/dunkel), Rechtsklick und Suchen ▸ Gleiche
    Serie, Ein-Klick (Fenster mit drei Quellen und Aufnahmeart Vertikal), Anpassen, Keine Serie und wieder, Stapel-Dialog,
    Einstellungen, aufgeräumt. Für Bildschirmfotos an einer **Katalog-Kopie** zusätzlich ein UI-Rundgang (`SmokeUiTour`, nur mit
    `LUMORA_UI_TOUR=series`; liest nur, keine Datei-Operation; Protokoll und Messdatei nur mit Zahlen).
16. **Messung** (Herberts PC, Debug-Build, Kopie seines Katalogs: 13 906 Dateien, Erkennung 230 Ordner / 13 387 Fotos / 319 Serien /
    81 vorhandene Ergebnisse in 35 s; Hintergrund während der Scroll-Messung pausiert, je 6 Durchgänge abwechselnd; letzter Rundgang
    nach dem Selbst-Review):

    | Messung | ohne | mit |
    |---|---|---|
    | Seitenabfrage Seite 1 der Bibliothek (500 Dateien), Median | 3,5 ms (Einklappen aus) | 8,6 ms (Einklappen an, 81 Ergebnisse) |
    | Serien je Seite (`GetMarksAsync`, 500 Dateien), Median | — | 2,5 ms (max 2,6 ms) |
    | Scrollen durch 500 Kacheln, jede mit Rahmen (je halbe Fensterhöhe bis zum Rendern), Median gesamt | 2 665 ms (ohne Rahmen) | 2 768 ms (mit Rahmen, +3,9 %) |
    | längster Scroll-Schritt, Median | 60,1 ms | 61,4 ms |

    Der erste Rundgang (Hintergrund aktiv, Rahmen noch mit `Opacity` und je Kachel neuem Stift) maß 3 019 → 3 771 ms (+25 %); danach
    geteilte Stifte und Dämpfung über den Stift statt über `Opacity` — seitdem im Rauschen (zweiter Rundgang 2 711 → 2 766 ms, +2 %).
    Bildschirmfotos und Messdatei außerhalb des Repos (`werkzeuge\runs\stufe2-teilb-bilder`).
17. **Mockup 28 nachgezogen:** Ansichten 1–3 (Rahmen statt Marke/Punkt, Legende im Flyout, Titelkachel ohne Stapel-Rand, Leiste ohne
    Probe-Vorschau, Anpassen über die Auswahl, Zustand „Nur in OneDrive“), 12 (volle Auflösung, „nebenbei weicht aus“), 15 (Teil
    Serien gebaut). Die Stricharten nähert das Mockup mit CSS-Rahmen an (durchgezogen, gestrichelt, gepunktet, doppelt).
18. **Tests:** `SeriesUiTests` (Rahmen-Regel, Strichmuster eindeutig, Farben hell/dunkel, Kachel und Tooltip, Gründe als Texte,
    Flyout-Zahlen, Filter, Serien-Leiste, Ein-Klick und Pfeil, Anpassen/Keine Serie/wieder, Stapel-Plan und -Auftrag, Einstellungen),
    `GallerySeriesQueryTests` (Filter, Titelbild, abgeleiteter Zustand, geöffnete Serie, Quellen einklappen mit Bereich, Abfrageplan),
    `SeriesBatchYieldTests` (Imaging). Registrierung: `AddSeriesUi()` als eigene Zeile in `App.ConfigureServices` nach `AddMergeUi()`.
19. **Offen:** falsch zugeordnete eigene Ergebnis-Datei lösen (Nr. 11); Arten und Zustand im intelligenten Album speichern; Serien
    im Rechtsklick der Lightbox; Titelkachel nach dem Zusammenfügen als Ergebnis; Probe-Vorschau (Stufe 3); Abnahme Stufe 2 bei
    Herbert.

## Nachtrag 0.5.54 — Befunde der Prüfung von Stufe 2 (Claude; Entscheidungen beim Beheben)

Eine unabhängige Prüfung von Stufe 2 fand neun Befunde (Liste und Tests im CHANGELOG 0.5.54). Entscheidungen, wo der Text oben offen
war oder sich ändert:

1. **Ein Ordner scheitert allein.** Jede unerwartete Ausnahme eines Ordners wird gefangen und protokolliert (Warnung nur mit Typ und
   Ordner-Id, die Meldung mit möglichen Pfaden nur auf Debug); der Ordner bekommt keinen neuen Stand und ist für den **nächsten**
   Durchgang vorgemerkt, der laufende geht mit den übrigen weiter — keine Schleife im selben Durchgang. Nach drei Fehlschlägen in
   einer Sitzung ruht der Ordner bis zum nächsten Start (`MaxFolderFailures`; sonst rechnete jeder Auslöser ihn erneut). Ganz abgebrochen bzw.
   wiederholt wird ein Durchgang weiterhin nur bei Abbruch, gesperrtem oder umziehendem Katalog. Die Suche nach vorhandenen
   Ergebnissen nimmt als Quellen nur Fotos, die die Erkennung im Ordner kennt (ohne „fehlt“, Ergebnisse, Fassungen).
2. **„Zur Serie hinzufügen“** nimmt nur vorhandene Einzelbilder (`Missing = 0`, kein `MergedPhotos`, kein `PhotoVariants`); der
   Eintrag ist für eine solche einzelne Kachel ausgegraut mit Grund (`PhotoMenuHost.AddToSeriesBlockedReason`), bei einer Auswahl nimmt
   der Dienst die passenden und meldet die Zahl. Ein hinzugefügtes Foto wird in
   derselben Transaktion in jeder anderen Serie **herausgenommen** (Origin 2, nicht gelöscht: so bleibt es dort auch bei einer neuen
   Erkennung draußen, und „Serie anpassen“ zeigt es dort gedimmt); Zahl, Titelbild und Zeitspanne beider Serien werden nachgezogen.
3. **Abgleich: „hinzugefügt“ vor „erkannt“** (ändert Punkt 4 „ein Foto in höchstens einer Serie — die größere erkannte gewinnt“):
   Fotos mit Origin 1 sind beansprucht, bevor erkannte Serien Fotos zugeteilt bekommen; bei Altbeständen mit demselben Foto in zwei
   Serien gewinnt die ältere Serie (kleinere Id).
4. **DJI-Ordner vor der Kamera-Gruppierung** (ändert Stufe A, Punkt 4): Ein Ordner mit DJI-Namen bildet **einen** Lauf aus den Fotos
   der Drohnen-Kamera(s) (bzw. einer Kamera mit DJI-Gimbal) und allen Fotos ohne Kamera; Fotos anderer Kameras laufen über die
   normale Erkennung. Ohne Drohnen-Foto zählt der Name allein für die Fotos ohne Kamera, solange keine andere Kamera bekannt ist
   (wie bisher). `DjiPanoramaFolderRule.Matches` (je Kamera-Gruppe) ist durch `SelectRun` ersetzt.
5. **Aufnahmeart aus dem Gimbal nur mit ≥ 80 % des Laufs** (vorher: der lokalen Fotos). Gimbal nur für einen Teil → „Automatisch“
   (0,6; mit Fotos nur online 0,5): weder die Winkel des Teils noch die Bildzahl sind dann verlässlich. Ganz ohne Gimbal (alles nur
   online bzw. ohne XMP) bleibt die Regel nach Bildzahl (26/21/9/3). Der Grund „n nur in OneDrive“ steht, sobald ein Foto des Laufs
   nur online liegt (folgt jetzt daraus, dass es ein Lauf ist).
6. **„Quellen einklappen“ nur, wo das Ergebnis an die Stelle der Quelle treten kann** (ändert Nachtrag 0.5.53 Nr. 8):
   `GalleryPageSource.CollapsesSources` — nie neben Suchbegriff (auch „Motiv: …“), Tags, Personen, Kategorien, Motiven bzw.
   Bildinhalt, Ort und Kartenausschnitt, Doppelte, Lieblinge, Tour, Album und Ablage („im Zweifel nicht“); Dateiart und Ordner
   bleiben; „Nur Favoriten“ und Mindest-Bewertung prüft die Bedingung am Ergebnis selbst (`rz.IsFavorite`, `rz.Rating`). Begründung:
   eine Quelle verschwindet nur, wenn ihr Ergebnis im selben Treffer-Satz erscheinen kann — die genaue Regel (das Ergebnis erfüllt
   den ganzen Filter) hieße, die ganze Bedingung ein zweites Mal für das Ergebnis zu rechnen.
7. **Keine Ergebnis-Suche für „Keine Serie“:** eine verworfene Serie bekommt kein vorhandenes Ergebnis verknüpft (das breite Bild
   bleibt ein gewöhnliches Foto).
8. **Lokal Nachzuholendes im Ordner-Stand** (ergänzt Punkt 14): neben „|o{n}“ (Kandidaten nur online) trägt
   `SeriesFolderScans.Signature` „|r{n}“, wenn eine lokale Datei nicht lesbar war (gesperrt) oder die Bildprüfung eines Laufs ausfiel,
   obwohl ein Nachbarpaar lokal liegt (Hilfsprozess aus, Vorschaubilder fehlen bzw. unlesbar) — nicht, wenn kein Nachbarpaar lokal
   liegt (das holt „|o“ nach) und nicht ganz ohne Bildprüfung. Beides prüft der erste Durchgang
   jeder Sitzung neu — kein Wiederholen in derselben Sitzung (kein Dauerlauf bei einem fehlenden Hilfsprozess). Kein neues Schema:
   ein Anhang der Signatur wie „|o“. `FileMetadataProbe` merkt sich einen Lesefehler nicht mehr (klein und sicher: nur der
   Fehlerfall wird nicht zwischengespeichert; ein gelungenes Lesen bleibt gemerkt), und ein unerwarteter Fehler beim Lesen der
   Aufnahmeangaben (kaputtes XMP) kostet nicht mehr Datum und Ort desselben Lesedurchgangs.
9. **Abgleich in der Schreib-Transaktion** (gewählte Variante von zweien): gespeicherte Serien und Ordnerinhalt liest die Erkennung
   nach `BEGIN IMMEDIATE` auf der Schreibverbindung, der Abgleich ist rein und läuft dort mit. Gewählt statt „`ChangedAtUtc` bzw.
   Signatur neu prüfen und den Ordner bei Abweichung verwerfen“, weil es günstiger **und** lückenlos ist: zwei kleine Abfragen über
   Indizes und ein Rechnen im Speicher (Millisekunden unter der Sperre), keine verworfene Arbeit, und jede Änderung — auch eine per
   Rückgängig zurückgeschriebene Zeile 8/9 — ist entweder schon gelesen oder wartet auf die Erkennung. Eine Prüfung über
   `ChangedAtUtc` hätte „herausnehmen“ ohne Zeitstempel-Änderung (Rückgängig) übersehen können.
10. **Kleineres:** `RefreshCounts` zieht `FirstCapturedAt`/`LastCapturedAt` aus den nicht herausgenommenen Fotos nach.
    Ein Ergebnis „extern“ (`MergedPhotoInfo.ExternalTools`, Rezept „{}“) wertet kein Rezept aus; die Lightbox zeigt Verfahren,
    Aufnahmeart, Quelle („anderes Programm · von der Serien-Erkennung zugeordnet“), Quellen und „Erstellt: mit einem anderen
    Programm · zugeordnet …“. `MergeRecipe.FromJson` liefert für ein Rezept ohne Optionen, Quellen oder Ausrichtung null.
    `SeriesBatchMerge.PlanAsync` plant nur offene Serien (nicht zusammengefügt, nicht verworfen).
11. **Flyout „Serien“:** Ursache des abgeschnittenen, von den Knöpfen der Ansichtsleiste überdeckten Flyouts in den Bildschirmfotos
    von 0.5.53 war die Aufnahme, nicht die Oberfläche: `WindowCapture.TrySaveWithPopups` zeichnete das Kind des Popups mit einem
    `VisualBrush` ohne festen Ausschnitt — dessen Inhalt reicht mit dem Schatten-Effekt (`DropShadowEffect`) über das Element
    hinaus, das Bild rückte um die Schattenbreite nach rechts und wurde am rechten Rand des Rechtecks beschnitten; rechts daneben
    blieb das Fenster sichtbar. Jetzt wird die Wurzel des Popup-Fensters mit festem Ausschnitt gezeichnet — wie auf dem Bildschirm.
    Platzierung, Breite und Z-Reihenfolge waren richtig (das Popup ist ein eigenes Fenster über allem). Zusätzlich hält
    `SeriesFilterDropDown.HorizontalOffsetFor` das Flyout ganz im Fenster, wenn die Zeile „Inhalt“ bei schmalem Fenster umbricht
    (rechtsbündig am Chip bleibt der Normalfall; der linke Rand hat Vorrang). Belegt im UI-Rundgang an einer frischen Katalog-Kopie
    (hell und dunkel; 1440 px: Flyout 875–1375 DIP, 1100 px: Zeile „Inhalt“ umgebrochen, 436–936 DIP — jeweils ganz im Fenster, alle
    Zahlen, „Erkennung aktuell“ und „Fertig“ vollständig). Die Messzeile „sichtbar für den Stapel“ hat jetzt eine Gegenprobe über
    `ListAsync`: 35 = 35 (der Rundgang von 0.5.53 nannte 0). Bilder und Messdatei außerhalb des Repos
    (`werkzeuge\runs\stufe2-fix-bilder`).
12. **Beobachtung durch die genauere Aufnahme (offen, nicht Teil dieser Befunde):** Das Untermenü „Bearbeiten ▸“ im Rauchtest-Bild
    zeigt jetzt oben keinen Rand — das Popup-Fenster selbst schneidet den oberen Rand seines Inhalts ab (gemessen: Fenster, Wurzel und
    Inhalt ohne Versatz, Abschneidung über den Ausschnitt der Popup-Wurzel, auch eine Sekunde später unverändert). Die alte Aufnahme
    zeichnete den unbeschnittenen Inhalt und verdeckte das. Vermutlich die Untermenü-Vorlage von WPF-UI, wenn WPF das Untermenü zum
    Bildschirmrand hin nach oben schiebt; am echten Bildschirm zu prüfen.

## Abnahme Stufe 2 — 2026-11-26

Herbert hat Stufe 2 in der laufenden App 0.5.54 auf seinem Katalog getestet und abgenommen („test erledigt“) und den Bau von
Stufe 3 freigegeben. Sein Protokoll zeigt Filter, Flyout und Serien-Leiste im Einsatz, keine Fehler und keine Warnungen.

Gegen die Abnahme in Punkt 19, gemessen an einer Kopie seines Katalogs nach dem ersten Serien-Durchgang (230 Ordner, 13 387 Fotos,
34 s, 0 Fotos nur online, keine Datei geöffnet, die nicht lokal lag):

| Aufnahmeart (DJI-Ordner) | Soll laut Punkt 19 (110 Ordner) | im Katalog | erkannt | Bildzahl |
|---|---|---|---|---|
| Kugel 360° | 48 | 15 | 15 | je 26 |
| Zylinder | 43 | 17 | 17 | je 21 |
| Perspektive | 6 | 1 | 1 | 9 |
| Vertikal | 3 | 5 | 5 | 4 × 3, 1 × 4 |
| andere Bildzahl, Aufnahmeart nach dem Gimbal | 10 | — | — | — |
| zusammen | 110 | 38 | 38 | — |

Gezählt nach der vorgeschlagenen Aufnahmeart (Stand nach 0.5.54). Die Abnahme-Messung in Nachtrag 0.5.52 Nr. 15 zählte nach der
Bildzahl und führte vier Ordner mit abweichender Bildzahl getrennt; sie stehen hier bei Zylinder bzw. Vertikal. Die 34 s stammen aus
Herberts Protokoll (Lumora 0.5.54, warmer Datei-Cache); Nachtrag 0.5.52 Nr. 15 maß den ersten Lauf mit kaltem Cache (85,5 s).

Im Katalog liegen erst 38 der 110 Drohnen-Ordner; alle 38 sind als Panorama-Serie mit der Aufnahmeart aus den Gimbal-Winkeln
erkannt. Die übrigen 72 werden erkannt, sobald Herbert sie einliest — derselbe Weg, nicht eigens nachgemessen. Der Erstlauf hat
Galerie und Lightbox nach Herberts Test nicht spürbar gebremst.

Offen aus Stufe 2 (nicht Teil der Abnahme, Nachtrag 0.5.53 Nr. 19 und 0.5.54 Nr. 12): falsch zugeordnete eigene Ergebnis-Datei
lösen, Arten und Zustand im intelligenten Album speichern, Serien im Rechtsklick der Lightbox, Titelkachel nach dem Zusammenfügen
als Ergebnis, Untermenü „Bearbeiten ▸“ oben ohne Rand (am echten Bildschirm zu prüfen). Die Probe-Vorschau gehört zu Stufe 3.

## Nachtrag 0.5.56 — Bau Stufe 3 Teil A (Claude; DNG 16 bit, TIFF, Größe, Lückenfüllung, Probe-Vorschau)

Stufe 3 („Panorama vollständig“) ist dreigeteilt: **Teil A** (dieser Nachtrag) baut alles ohne Oberfläche, **Teil B** Fenster
(Quelle, Format, Größe), Einstellungs-Seite und die Probe-Vorschau in der Serien-Leiste auf den Schnittstellen unten (Nr. 13),
**Teil C** später Hugin (Abnahme Nr. 2). Anlass: Die 38 Drohnen-Ordner des Katalogs (Abnahme Stufe 2) enthalten nur DNG — Ein-Klick und
Stapel liefen für sie bisher ins Leere (Nachtrag 0.5.46 Nr. 10). Entscheidungen beim Bau, wo der Text oben offen war oder abweicht:

1. **Die DNG der Drohne (nur den Dateikopf gelesen, eine Datei je Ordner):** 5 568 × 3 648, 16 bit, unkomprimiert, ein Streifen,
   Bayer RGGB, aktive Fläche ab Spalte 96 (5 472 × 3 648), Standard-Zuschnitt 5 464 × 3 640, Schwarzwert 4 096 je Stelle (12-bit-Daten
   × 16), Weiß 65 535; ColorMatrix1 (Normlicht A) und ColorMatrix2 (D65), Kamera-Neutral, **Kameraprofil mit HueSatMap 18 × 6 × 1 je
   Lichtart** (keine ForwardMatrix, keine LookTable), Opcode-Liste 3 mit GainMap und WarpRectilinear, Ausrichtung 1, Brennweite KB 28 mm,
   Gimbal im XMP von IFD0.
2. **DNG-Kopf (`DngHeader`) in `Lumora.Imaging.Protocol.Raw` (Abweichung: das Projekt war nur Nachrichten).** Lumora (Analyse:
   „unterstütztes DNG?“) und der Hilfsprozess (Entwicklung) brauchen dieselbe Regel; das Projekt bleibt ohne Abhängigkeiten, liest nur
   den Kopf (wenige KB) und wirft nie. Unterstützt: unkomprimiert, 8 oder 16 bit, 2 × 2-Bayer (RGGB/BGGR/GRBG/GBRG), Streifen oder
   Kacheln, Intel oder Motorola, Rohbild in IFD0 oder SubIFD, Linearisierungstabelle, Schwarzwert je Wiederholstelle plus Zeilen-/
   Spaltenversatz, aktive Fläche, Standard-Zuschnitt. Sonst ein Grund-Code (`compression:7` verlustfrei JPEG, `linear-raw`, `bits:12`
   gepackt, `cfa`, `planar`, `no-color`, `no-white`, `no-raw`, `header`). `RawFormats` ist die gemeinsame Liste der Rohformate.
3. **Eigene 16-bit-Entwicklung (`Worker/Raw`, WIC-frei, Port aus Spike 20):** Rohwerte zeilenweise aus der Datei, Linearisierung,
   Schwarz-/Weißwert, **gemeinsamer Weißabgleich**, GainMap der Liste 2 (Rohbild), Entmosaiken (OpenCV kantenbewusst, 16 bit; für die
   Vorschau 2 × 2 zusammengefasst und verkleinert — 8 bit), Reißverschluss am Rand gesättigter Flächen per 3 × 3-Median,
   **Lichter-Rekonstruktion** (Farbverhältnisse aus hellen, ungesättigten Nachbarn per Push-Pull — kein Magenta/Cyan; nach Neutral
   nur, wo alle drei Kanäle sättigen, z. B. die Sonne — **Abweichung vom Spike**, Nr. 16), GainMap der Liste 3 je Ebene, **Farbe nach der DNG-Spezifikation** (Weißpunkt aus dem
   Kamera-Neutral iterativ, Farbtemperatur nach Robertson, ColorMatrix bzw. ForwardMatrix nach Kehrwert der Temperatur zwischen beiden
   Lichtarten gemischt, Analog-Balance und Kalibrierung, Bradford nach D50) in **ProPhoto linear**, dort das **Kameraprofil
   (HueSatMap, gemischt wie die Matrizen; LookTable nach der Belichtung)** — der offene Punkt aus Spike 20 („Himmel lavendel“) —, dann
   die Belichtung der Serie, sRGB linear (außerhalb von sRGB zur Leuchtdichte hin entsättigt), **farbtonerhaltende Schulter** (ab 0,8),
   sRGB-Gamma und **sanftes S (a = 0,2)** wie Spike 20 und die Kalibrierung von Stufe 1, Farbrauschminderung (Cr/Cb, σ 1,5),
   **WarpRectilinear** (Verzeichnung, Lanczos4; Abweichung vom Spike, der sie in die Projektion rechnete — so bleibt die Kette
   unverändert, die Restverzeichnung k1/k2 schätzt sie wie bei JPEG), Standard-Zuschnitt, **Ausrichtung**, **Schärfung** nur in voller
   Auflösung (Unschärfemaske σ 0,9 px, 70 %, Schwelle 3/255, Überschwinger auf die 3 × 3-Nachbarschaft begrenzt — Spike 20).
4. **Entwicklung der Serie (`RawDevelopSpec`):** Weißabgleich = Median der Kamera-Neutrale aller DNG, Belichtung je Bild nach EXIF
   (Zeit · ISO / Blende²) gegenüber dem Median, gemeinsame Belichtung aus einer Stichprobe der Rohwerte (jede 16. Zeile/Spalte, Median
   des größten Kanals → 0,10 linear, 0,7…3). Der Hilfsprozess bestimmt sie beim Ausrichten und meldet sie (`EstimateResult.Development`);
   sie steht im Rezept und geht ins Rendern — volle Auflösung und „Neu berechnen…“ haben dieselbe Farbe wie die Vorschau.
5. **Rückfall:** nicht unterstützte DNG und andere Rohformate liest die **Raw-Bilderweiterung** gezielt über ihre CLSID (WPF nähme bei DNG
   den eingebauten Decoder mit der 960 × 640-Vorschau), 8 bit, Ausrichtung aus dem Kopf; fehlt sie, ist die Quelle nicht lesbar
   (Zustand `Raw`, Grund). Ob sie da ist, meldet der Hilfsprozess (`CapabilitiesRequest` → `MergeAvailability.RawCodec`).
6. **16 bit durch die Kette (Rendern):** Liest eine Quelle selbst entwickelt, rechnet die ganze Kette 16 bit; 8-bit-Quellen derselben
   Auswahl werden gestreckt (× 257). 16 bit: Photometrie, Belichtung in Blöcken (angewandt), Verzerren, Überblenden, Füllen,
   Tonwert-Angleich (Lab in Gleitkomma, Kurve zwischen den 256 Stützstellen), Farbverstärkung (gewünschte Verstärkung aus dem 8-bit-Lab,
   angewandt im linearen Licht mit 16-bit-Tabellen), Ausgabe. **8 bit bleiben**, was nur misst: Naht-Maßstab (Graph-Cut, Blockverstärkung
   berechnen), Schärfekarte und Entgeisterung (auf 8-bit-Stufen skaliert), Tonwert-Statistik, die Vorschau. **Überblenden mit 14 bit**
   (Abweichung von „16 bit“): Die Laplace-Pyramide bleibt CV_16S, die Bilder gehen × ¼ hinein — so passen Ebenen und Nahtsummen
   (Gewichte bis ≈ 2) ohne Überlauf; 64-mal feiner als 8 bit, mehr als die 12 bit der Drohne, ohne den Speicher einer 32-bit-Pyramide.
   JPEG wird erst beim Schreiben 8 bit.
7. **Quelle wählen (`MergeOptions.Source`, null = Einstellung):** Ein RAW und sein JPEG (gleicher Ordner, gleicher Namensstamm) sind
   **ein** Foto; fehlende Geschwister holt die Analyse aus dem Katalog. **Automatisch = RAW, wenn für alle eingebundenen Fotos ein
   unterstütztes DNG da ist, sonst JPEG** — gemischt sprängen Farbe (eigene Entwicklung gegen Kamera-JPEG) und Genauigkeit an den Nähten.
   JPEG/RAW gilt je Foto mit beiden Fassungen; ein RAW ohne JPEG ist immer RAW (eigene Entwicklung, sonst Raw-Bilderweiterung, sonst
   nicht lesbar). Ein DNG nur in OneDrive gilt bis zum Download als entwickelbar (der Kopf wird nie gelesen); der Hilfsprozess entscheidet
   endgültig (`EstimateResult.Sources`). Eine andere Quelle liest andere Dateien — die Sitzung richtet neu aus. Hinweise `raw-dng:n`,
   `raw-codec:n`, `raw-replaced:n`, `raw-excluded:n`, Satz `MergeSourceSummary.Reason` (`source:auto-raw` …).
8. **TIFF 16 bit:** Der Hilfsprozess schreibt RGB 16 bit unkomprimiert (Streifen ≈ 1 MB, Intel) mit einem zur Laufzeit erzeugten
   sRGB-Profil (ICC v2, keine Profildatei); Lumora hängt EXIF (Kamera, Aufnahmezeit, Zeitversatz, sRGB, Maße), das **ganze GPS-Verzeichnis
   der Ortsquelle** (auch aus einem DNG) und XMP (CreatorTool, Verfahren, Quellenzahl, GPano bei 2 : 1) **hinten an** und stellt den
   Zeiger im Kopf um (`MergeExifWriter.WriteTiff`) — die Bilddaten werden nie gelesen. **Kein BigTIFF** (Windows/WIC liest es nicht):
   über 4 GiB bzw. 65 535 px Kante wählt der Hilfsprozess die größte passende Stufe (`size-reduced:tiff-size`/`tiff-edge`). Ziel
   `<erstes Bild>_panorama.tif`; Katalog, Vorschaubild (WIC liest 48 bit), Rückgängig und „Neu aufbauen“ laufen wie bei JPEG (gleicher
   Datei-Vorgang, keine Endungs-Regel).
9. **Größe (`MergeSaveOptions.Size`, Einstellung `merge.size`):** Voll (Standard), 16K, 8K lange Kante (Maßstab = Kante / lange Kante,
   nie größer als voll). `IMergePreviewSession.Estimate(format, size)` liefert je Größe machbar ja/nein mit Grund und Zahl
   (`MergeSizeEstimate`; Speicher mit 6 Byte je Quell-Pixel bei DNG und dem 16-bit-Ergebnis, JPEG- bzw. TIFF-Kante, TIFF 4 GiB).
   **Fehler gefunden und behoben (seit 0.5.46):** Die Suche nach der nächsten kleineren Stufe (`StepBelow(x − 1e-9)` mit Toleranz 1e-9)
   lieferte dieselbe Stufe zurück — reichte der Speicher für volle Auflösung nicht, hing der Hilfsprozess (bis zur Stille-Grenze von
   10 min), und die Schätzung im Fenster ebenso. Jetzt die nächste Stufe darunter; Test mit knappem Budget.
10. **Lückenfüllung (`GapFiller`):** „Lücken füllen“ und Zenit/Nadir des 2 : 1-Bilds **mehrstufig**: gedeckte Pixel in einer Bildpyramide
    grob nach fein in die Lücke ziehen (Push-Pull, der Rand passt stetig an), feines Korn wie in der Umgebung; auf einer Fassung ≤ 4 MP,
    zurück in Streifen nur in die Lücken (keine Gleitkomma-Kopie in voller Größe). **Pole als Blick senkrecht nach oben bzw. unten**
    (gnomonisch, ≤ 2 048 px) gefüllt und zurück projiziert — sonst liefe die Füllung zum Pol hin in Streifen. **LaMa**, wenn das Modell
    `enhance.inpaint` geladen ist: Rendern mit `ExternalFill` füllt zuerst selbst, legt verkleinerte Ausschnitte (Pol-Ansichten bzw. bis
    24 sich überlappende Kacheln, je ≤ 1 024 px, PNG; reichen 24 nicht für alle Lücken, werden die Kacheln größer statt einen Teil des
    Rands auszulassen) in den Temp-Ordner des Katalogs und wartet (`AwaitingFill`); Lumora füllt sie über
    den ONNX-Weg von „Foto verbessern“ (`IMergeInpainter` → `EnhanceMergeInpainter`, `IEnhanceEngineFactory`/`IEnhanceImageCodec`, ein
    Modell-Lauf je Speichern, Grafikkarte nach `enhance.useGpu`), `FillRequest` setzt sie weich ein (Kosinus-Fenster zwischen Kacheln, vom Lückenrand her über 0,5 % der
    kurzen Seite überblendet) und schreibt. Lumora hält nur die Ausschnitte im Speicher. Ohne Modell bzw. `UseInpaintModel = false` bleibt
    es beim OpenCV-Füllen; nichts wird heruntergeladen.
11. **Probe-Vorschau (`ISeriesProbePreviewService`):** Mini-Panorama (≤ 1,2 MP) aus den Vorschaubildern im Cache — eine Quelldatei wird
    nie geöffnet, also auch kein Platzhalter; fehlen mehr als ein Drittel, „geht nicht“ mit Grund `thumbnails:n` (Vorschaubilder werden
    dafür nicht erzeugt). Gimbal und Brennweite aus `FileCaptureDetails`, Aufnahmeart aus der Serie, Farbe kräftiger aus den
    Einstellungen. Datei `Vorschaubilder\_series\{Bibliothek}\{Serie}_{Schlüssel}.jpg` (versteckte Bibliothek: im Container; der
    Hilfsprozess schreibt in den Temp-Ordner, Lumora verschiebt); Schlüssel =
    Signatur, Zahl, Fotos samt Vorschaubild ja/nein, Aufnahmeart, Änderungszeit — jede Änderung macht sie ungültig, ältere Fassungen
    derselben Serie werden ersetzt, Dateien entfernter Serien räumt `CleanupAsync` (auch nach `SeriesChangedMessage`) weg. Nur auf
    Abruf, eine zur Zeit, zwei Threads, niedrige Priorität, kein schwerer Lauf; wartet, solange der Benutzer auf ein Rechnen wartet
    (`IForegroundWork`). Zustand None / Running / Ready / Failed mit Grund, Ereignis `Changed`.
12. **Einstellungen:** `merge.source` (Auto), `merge.format` (Jpeg), `merge.size` (Full); `RememberChoicesAsync` merkt nur diese Schlüssel.
    Protokoll-Version 3 (`fill`, `capabilities`/`capable`; Felder `Development`, `Sources`, `Format`, `Bits`, `ExternalFill`,
    `AwaitingFill`, `FillPatches`). Rezept: `development`, `format`, `size` (ältere Rezepte: JPEG, voll).
13. **Schnittstellen für Teil B:**
    - `IMergeService.AnalyzeAsync(fileIds, MergeSourceChoice)` → `MergeAnalysis.Source` (`MergeSourceSummary`: Wahl, tatsächlich, Fotos,
      mit RAW, mit DNG 16 bit, mit JPEG, `ChoiceMatters`, Satz) und je Quelle `MergeSourceInfo.Decode`/`RawFileId`/`JpegFileId`/`RawReason`;
      `GetAvailabilityAsync` → `RawCodec`, `RawCodecVersion`; `RememberChoicesAsync(source, format, size)`.
    - `MergeOptions.Source` (`UpdateAsync` mit anderer Quelle richtet neu aus); `MergeSaveOptions.Format`, `.Size`, `.UseInpaintModel`;
      `MergeSaveResult.Format`, `.Bits`; `MergePreview.RenderBits`; `IMergePreviewSession.Estimate(format, size)` mit `Sizes`
      (`MergeSizeEstimate`: Größe, Maße, Maßstab, machbar, Grund, Speicher, Platz, `SameAsFull`) und `SourceReports`
      (`MergeSourceReport`: Leseweg, Bits, volle Maße, Rückfallgrund).
    - `MergeSettings.Source/Format/Size`; Texte `MergeTexts.Note` für `size-reduced:tiff-size|tiff-edge`, `fill:external:n`.
    - `ISeriesProbePreviewService.GetAsync/RequestAsync/CleanupAsync`, `Changed`, `SeriesProbe` (Zustand, Pfad, Maße, Grund-Code und
      Satz, genutzte Vorschaubilder).
14. **Rauchtest:** kein neuer Schritt. Teil A hat keine Oberfläche, und ein Schritt mit DNG bräuchte einen DNG-Schreiber im App-Code
    (der Rauchtest lebt in `Lumora.Wpf`); den Weg Ende-zu-Ende prüfen die Dienst-Tests mit echtem Hilfsprozess. Der Schritt kommt mit
    Teil B (Quelle und Format im Fenster).
15. **Speicherspitze beim Rendern aus DNG (gemessen, Kugel-14):** 7,7 GB statt 5,5 GB mit 8-bit-Quellen. Werden die 16-bit-Quellen doppelt
    gehalten? **Nein** — Spur je Schritt (Arbeitsspeicher des Hilfsprozesses): nach dem Lesen 3,4 GB (26 Quellen × 19,9 MP × 6 Byte =
    3,1 GB statt 1,55 GB in 8 bit), Spitze am Anfang des Verzerrens, wenn noch alle Quellen leben und die Pyramide des Überblendens
    (≈ 2,2 GB, unabhängig von der Bittiefe) und die ersten Teilbilder dazukommen; danach fällt er mit jeder freigegebenen Quelle. Die
    Quellen werden in place belichtet (Photometrie) und nach ihrem letzten Teil freigegeben wie in Stufe 1. Mehr als nötig belegten
    zwei Zwischenpuffer je Teilbild, die die 16-bit-Teile verdoppelten: die Verstärkungskarte der Blockbelichtung entstand in voller
    Teilgröße als Gleitkomma-Bild (12 Byte je Pixel — größer als das Teilbild), und das Überblenden legte eine 14-bit-Kopie neben das
    16-bit-Teilbild. Beides behoben (Karte zeilenweise, Umwandlung an Ort und Stelle; wirkt auch für JPEG-Quellen): 7,7 → 7,3 GB. Der
    Rest ist die doppelte Größe der Quellen selbst — für die Genauigkeit nötig. Die Schätzung (`PeakBytes`, Nr. 9) rechnet dafür
    8,3 GB und liegt damit sicher darüber.
16. **Messung an echten Drohnen-DNG** (Herberts PC, Release, Hilfsprozess; nur lesend; Werkzeug `Lumora.PerfTests stufe3-messung`,
    Bilder und Zahlen außerhalb des Repos in `werkzeuge\runs\stufe3-messung`, je Satz ein auf 3 000 px verkleinertes Ergebnis; Sätze
    anonym „Kugel-1 … Kugel-15“, „Zylinder-1“). Volle Auflösung, JPEG, alle Kerne; „Rendern“ enthält Lesen und Entwickeln aller DNG
    (≈ 33 s für 26 × 20 MP, zwei zugleich):

    | Satz | Quellen | Leseweg | Ausrichten | Rendern voll | Spitze | Ergebnis | Datei | Prüfung |
    |---|---|---|---|---|---|---|---|---|
    | Kugel-14 | 26 DNG | eigene Entwicklung, 16 bit | 21,8 s / 1,87 GB | 120,4 s | 7,10 GB | 27 132 × 6 149 (167 MP) | JPEG 40,3 MB | bestanden |
    | Kugel-14 | 26 DNG | Raw-Bilderweiterung, 8 bit | – | 108,5 s | 5,36 GB | 27 178 × 6 177 | JPEG 43,0 MB | bestanden |
    | Kugel-15 | 26 DNG | eigene Entwicklung, 16 bit | 20,4 s / 1,85 GB | 117,8 s | 7,89 GB | 27 149 × 6 128 (166 MP) | JPEG 34,8 MB | bestanden |
    | Kugel-15 | 26 DNG | eigene Entwicklung, **TIFF 16 bit** | – | 121,5 s | 7,58 GB | 27 148 × 6 133 | TIFF 999 MB | bestanden |
    | Zylinder-1 | 21 DNG | eigene Entwicklung, 16 bit | 22,5 s / 1,68 GB | 120,0 s | 6,34 GB | 17 116 × 6 656 (114 MP) | JPEG 16,5 MB | bestanden |

    Zum Vergleich Stufe 1 (Nachtrag 0.5.46 Nr. 8, Drohne-360-A = Kugel-14 aus 8-bit-JPEG der Spike-Entwicklung): 78,9 s / 5,5 GB. Die
    Spitze schwankt von Lauf zu Lauf (Kugel-15: 7,07 / 7,58 / 7,89 GB; Kugel-14: 7,27 / 7,16 / 7,10 GB — Zeitpunkt der Freigaben in
    den parallelen Teilen), die Schätzung (8,3 GB) lag immer darüber. Vorschaubild des TIFF (WIC, 48 bit): 1 770 × 400 in 1,1 s,
    + 18 MB. Die TIFF- und die Raw-Bilderweiterungs-Zeile stammen aus einem Lauf vor der Lichter-Änderung unten (Zeit und Speicher
    hängen nicht davon ab).

    **Lichter im Gegenlicht (Abweichung von Spike 20):** In Kugel-15 (Sonne im Bild) machte der Zug nach Neutral, sobald ein zweiter
    Kanal ≥ 85 % sättigt (Spike 20: bis 0,8), aus dem knapp gesättigten Himmel um die Sonne je Bild weiße Ellipsen mit
    Magenta-/Cyan-Säumen — vermutlich die Form der Vignettierung, die erst danach ausgeglichen wird (GainMap der Liste 3); derselbe
    Fehler steckt im Spike-Ergebnis
    (Runde 2, Drohne-360-B). Verglichen an der Vorschau: 0,8 deutliche Ellipsen, 0,3 schwächer, 0 keine — die Sonne bleibt weiß (alle
    drei Kanäle gesättigt), die Farbe kommt aus den Verhältnissen der ungesättigten Nachbarn. Gewählt: nach Neutral nur, wo alle drei
    Kanäle sättigen. Kugel-14 (ohne Sonne) ändert sich kaum (ΔE zu Photoshop 4,25 → 4,23). Leichte lila Säume am Horizont neben der
    Sonne bleiben (Nr. 18).

    **Farbkennzahlen** (wie Nachtrag 0.5.46 Nr. 8: L*/C*/a*/b* auf 3 000 px verkleinert über gedeckte Pixel, ΔE = Abstand der
    Mittelfarbe, abgeschnitten = Kanal 0/255 in voller Auflösung):

    | Satz | Fassung | L* | L* Std | C* | a* | b* | ΔE Mittelfarbe zu Photoshop | abgeschnitten |
    |---|---|---|---|---|---|---|---|---|
    | Kugel-14 | Spike Runde 2 | 47,4 | 19,0 | 22,5 | 0,6 | −9,9 | 4,8 | 0,01 % |
    | Kugel-14 | Stufe 1 Standard (Quellen: Spike-Entwicklung, 8 bit) | 43,5 | 19,0 | 31,8 | 0,8 | −10,0 | 2,7 | 0,15 % |
    | Kugel-14 | **Stufe 3, eigene Entwicklung 16 bit** | **42,4** | **18,1** | **33,4** | **−2,2** | **−8,5** | **4,2** | **2,0 %** |
    | Kugel-14 | Stufe 3, Raw-Bilderweiterung 8 bit | 45,7 | 19,8 | 36,1 | 1,7 | −13,6 | 3,6 | 3,1 % |
    | Kugel-14 | Photoshop (bearbeitet) | 43,5 | 20,2 | 31,7 | −0,8 | −12,3 | 0 | 23,2 % |
    | Kugel-15 | Spike Runde 2 | 49,7 | 23,4 | 21,0 | 1,4 | −9,3 | 6,1 | 0,00 % |
    | Kugel-15 | **Stufe 3, eigene Entwicklung 16 bit** | **40,7** | **21,1** | **32,1** | **−0,9** | **−10,9** | **14,9** | **1,1 %** |
    | Kugel-15 | Photoshop (bearbeitet) | 55,3 | 29,5 | 28,3 | −0,6 | −7,6 | 0 | 27,5 % |

    Ergebnis: Kugel-14 trifft Helligkeit (L* 42,4 zu 43,5) und Buntheit (105 %), ist aber grüner und weniger blau als Photoshop
    (ΔE 4,2 statt 2,7 in Stufe 1). Ursache ist das Kameraprofil (HueSatMap): ohne Profil a* −0,4 statt −2,1 bei L* + 1,8 (Vorschau
    Kugel-15) — dafür ist der Himmel blau statt lavendel (der offene Punkt aus Spike 20). Kugel-15 ist deutlich dunkler als Photoshop
    (L* 40,7 zu 55,3) und als der Spike (49,7): gleiche gemeinsame Belichtung wie im Spike (0,82 — die Sonne hebt den Median des
    hellsten Kanals), das Kameraprofil kostet ≈ 1,8 L*, die Grundkurve ≈ 0,8 L*, der Rest kommt vom Tonwert-Angleich, der wie in
    Stufe 1 der Helligkeit der Quellen folgt (der Spike hatte keinen). Die Photoshop-Fassungen sind bearbeitet. Ob die Belichtung im
    Gegenlicht heller werden soll, urteilt Herbert an den verkleinerten Bildern (Nr. 18).

    **Stapel aller 15 Kugel-Sätze** (wie der Stapel im Hintergrund: nacheinander, halbe Kerne, Hilfsprozess mit niedriger Priorität,
    volle Auflösung, JPEG; große Ergebnisse danach gelöscht, verkleinerte behalten):

    | Satz | Ausrichten | Rendern voll | zusammen | Spitze | Ergebnis | Prüfung (Rest-Abweichung, Naht-NCC) |
    |---|---|---|---|---|---|---|
    | Kugel-1 | 21,9 s | 126,7 s | 155,7 s | 7,13 GB | 27 146 × 6 143 | bestanden (5,0 px, 0,75) |
    | Kugel-2 | 20,7 s | 127,0 s | 154,1 s | 7,49 GB | 27 166 × 6 141 | bestanden (3,1 px, 0,80) |
    | Kugel-3 | 29,0 s | 125,9 s | 161,4 s | 6,95 GB | 26 976 × 6 122 | bestanden (6,9 px, 0,64) |
    | Kugel-4 | 24,0 s | 119,5 s | 150,2 s | 7,44 GB | 27 154 × 6 153 | bestanden (2,5 px, 0,87) |
    | Kugel-5 | 26,2 s | 131,0 s | 164,6 s | 7,17 GB | 27 290 × 6 164 | bestanden (7,2 px, 0,45) |
    | Kugel-6 | 20,6 s | 121,7 s | 148,9 s | 7,23 GB | 27 136 × 6 166 | bestanden (3,0 px, 0,84) |
    | Kugel-7 | 22,6 s | 116,2 s | 146,0 s | 7,06 GB | 27 134 × 6 098 | bestanden (4,6 px, 0,43) |
    | Kugel-8 | 22,5 s | 114,5 s | 143,8 s | 6,88 GB | 27 109 × 6 141 | bestanden (3,6 px, 0,86) |
    | Kugel-9 | 20,6 s | 113,1 s | 140,4 s | 7,67 GB | 27 163 × 6 142 | bestanden (4,2 px, 0,80) |
    | Kugel-10 | 21,6 s | 116,5 s | 144,6 s | 7,03 GB | 27 143 × 6 137 | bestanden (2,0 px, 0,91) |
    | Kugel-11 | 22,5 s | 116,1 s | 145,0 s | 7,28 GB | 27 129 × 6 160 | bestanden (5,6 px, 0,77) |
    | Kugel-12 | 23,3 s | 119,6 s | 149,5 s | 7,60 GB | 27 136 × 6 141 | bestanden (3,7 px, 0,84) |
    | Kugel-13 | 21,8 s | 119,2 s | 147,8 s | 7,51 GB | 27 124 × 6 148 | bestanden (1,5 px, 0,92) |
    | Kugel-14 | 23,8 s | 114,9 s | 148,0 s | 7,15 GB | 27 132 × 6 149 | bestanden (1,9 px, 0,83) |
    | Kugel-15 | 24,1 s | 119,9 s | 153,3 s | 7,30 GB | 27 149 × 6 128 | bestanden (3,9 px, 0,78) |

    Kein Absturz, kein Fehler, alle 15 bestanden (26 DNG je Satz, alle eigene Entwicklung 16 bit). Gesamt 37,6 min
    (140–165 s je Satz, im Mittel 150 s), Spitze höchstens 7,67 GB. Mit halben Kernen nicht langsamer als mit allen
    (Kugel-14: 114,9 s gegenüber 120,4 s im Einzellauf) — die Laufzeit hängt hier kaum an der Kernzahl (Ursache nicht untersucht;
    die DNG werden zu zweit gelesen). Danach im Mess-Ordner nur die verkleinerten Ergebnisse (22 MB).
17. **Tests (keine externen Assets, DNG zur Laufzeit geschrieben — `SyntheticDng`: sRGB → XYZ → erfundene ColorMatrix → Mosaik RGGB,
    Schwarzwert, optional Vignettierung + GainMap, Ausrichtung, HueSatMap, GPS, Big Endian, Kompressions-Tag):** `DngDevelopmentTests`
    (Kopf und Gründe, Farbe ohne Kurve auf ≤ 3,5 Stufen wie das Ausgangsbild, Weißabgleich der Serie, > 600 Stufen in einem Verlauf,
    Lichter ohne Farbstich, GainMap, Ausrichtung, Kameraprofil, Big Endian, Leseweg und Gimbal), `Stage3ChainTests` (Kette in 16 bit →
    TIFF 48 bit mit sRGB-Profil und > 256 Stufen, JPEG aus 16 bit, TIFF-Grenze und Speicher-Budget wählen die größte passende Stufe,
    Füllen in 8/16 bit ohne harte Kante, Pole rundum stetig, LaMa-Ausschnitte mit Ersatz weich eingesetzt und bei langen Rändern alle
    Lücken abgedeckt, TIFF-Schreiber verlustfrei),
    `MergeSizeTests` (16K/8K, JPEG-/TIFF-Kante, 4 GiB, Speicher), `MergeDngServiceTests` (DNG-Auswahl → Vorschau 16 bit → TIFF mit
    Zeit, ganzem GPS aus der DNG-Ortsquelle, XMP, Profil, Rezept mit Entwicklung, Rückgängig; Quelle Automatisch/JPEG/RAW samt Wechsel in
    der Sitzung; Ein-Klick und Stapel mit DNG-Serien; „Lücken füllen“ mit LaMa-Ersatz und abgewählt; `EnhanceMergeInpainter` über den
    Fake-Motor von „Foto verbessern“), `SeriesProbePreviewTests` (aus Vorschaubildern bei gelöschten Quelldateien, Zwischenspeicher,
    ungültig bei geänderter Serie, Aufräumen, zu wenige Vorschaubilder, wartet ohne Vorrang, Zwischendatei nur im Temp-Ordner), `MergeSettingsStoreTests` (Quelle/Format/
    Größe), in `Lumora.Tests` `MergeExifWriterTiffTests` (angehängte Metadaten, Bilddaten Byte für Byte, Katalog-Ort ohne GPS, kein TIFF).
18. **Offen:** Oberfläche (Teil B: Quelle, Format, Größe im Fenster, Einstellungs-Seite, Probe-Vorschau in der Serien-Leiste,
    Rauchtest-Schritt), Hugin (Teil C); verlustfrei JPEG-komprimierte DNG (Handys, Adobe-Konverter) entwickelt Lumora nicht selbst
    (Rückfall Raw-Bilderweiterung); WarpRectilinear nutzt die Grün-Ebene für alle Kanäle (Farbsaum der Drohne < 1 px); weiche
    Farbraum-Kompression statt Entsättigen bis zum Rand; Farbe der eigenen Entwicklung gegen Photoshop (Nr. 16: Kugel-14 grüner,
    Kugel-15 im Gegenlicht deutlich dunkler; leichte lila Säume am Horizont neben der Sonne) urteilt Herbert an den verkleinerten
    Bildern; LaMa nur mit Ersatz-Motor geprüft (das echte Modell an einem echten Panorama mit Lücken noch nicht); Vorschaubild eines
    TIFF über 2 GB nicht gemessen; bekannter Wettlauf im Rauchtest „Ordner in den Papierkorb → Rückgängig“ (`UNIQUE constraint
    failed: Thumbnails`) unverändert.

## Nachtrag 0.5.57 — Bau Stufe 3 Teil B (Claude; Oberfläche für Quelle, Größe, TIFF, Probe-Vorschau, Reste aus Stufe 2)

Teil B baut die Oberfläche auf den Schnittstellen aus Teil A (Nachtrag 0.5.56 Nr. 13) und die offenen Reste aus Stufe 2 (Nachtrag 0.5.53
Nr. 19). Entscheidungen beim Bau, wo der Text oben offen war oder abweicht:

1. **Quelle im Fenster** (`MergeViewModel.Output.cs`, rechts oben vor der Aufnahmeart — sie bestimmt, welche Dateien gelesen werden): drei
   Knöpfe Automatisch / JPEG / RAW, darunter der Satz der Analyse (`MergeSourceSummary.Reason`) und die Hinweise (`raw-dng`, `raw-codec`,
   `raw-replaced`, `raw-excluded`, je Grund-Code des DNG-Kopfs ein Satz über `MergeTexts.RawReason`, nach der ersten Vorschau „Gelesen: 26 ×
   DNG · eigene 16-bit-Entwicklung“ aus `SourceReports`). Diese Hinweise stehen nur dort, nicht mehr im Streifen über der Bühne. Ohne
   JPEG/RAW-Paar (`ChoiceMatters` falsch — etwa die Drohnen-Ordner nur mit DNG) sind die Knöpfe ausgegraut, der Satz sagt „Nur RAW: …“.
   **Ein Wechsel** analysiert mit der neuen Wahl neu (andere Dateien: JPEG- statt RAW-Fassung), baut den Filmstreifen neu — die Haken
   bleiben je Foto über alle Fassungen (`MergeSourceItem.PhotoFileIds`) — und startet eine **neue Vorschau-Sitzung** (statt `UpdateAsync`
   mit anderer Quelle in derselben Sitzung): sonst zeigte der Filmstreifen JPEG, während die Sitzung RAW rechnet. Gemerkt wird die Wahl erst
   nach gelungener Analyse; scheitert sie, springt der Knopf zurück. Liegt die andere Fassung nur in OneDrive, fragt das Fenster wie beim
   Öffnen. Die Filmstreifen-Marke nennt den Leseweg („DNG 16 bit“, „RAW 8 bit“).
2. **Ausgabe JPEG / TIFF 16 bit** und **Größe Voll / 16K / 8K:** Ausgabe ändert nur Dateiendung und Schätzung (keine neue Vorschau). Die
   Größen kommen aus `Estimate(format, size).Sizes`, je Größe ein Knopf mit Maßen, Megapixeln und Platz; nicht machbar (Speicher, JPEG- bzw.
   TIFF-Kante, 4 GB) → ausgegraut mit dem Grund samt größter passender Größe, **mit der vollen Auflösung gleich** (Panorama kürzer als die
   Stufe) → ausgegraut „wie die volle Auflösung“. Gewählt bleibt der Wunsch (Einstellung bzw. letzte Wahl), solange er machbar ist — ein
   Wunsch „16K“ über einem kleineren Panorama gilt als „Voll“ (16K begrenzt nur) —, sonst die größte machbare kleinere Stufe; ist keine machbar, bleibt der Wunsch und der Hilfsprozess nimmt die größte passende Stufe (Hinweis am
   Ergebnis). Ohne Größenliste (ältere Sitzung) zeigt das Fenster wie in Stufe 1 „Volle Auflösung“ bzw. „Größte passende“.
3. **Lücken mit LaMa füllen:** Haken nur wählbar, wenn das Modell „Entfernen“ geladen ist (`IMergeService.IsInpaintModelReadyAsync`, neu —
   das Fenster bleibt so ohne Zugriff auf `IMergeInpainter`); sonst ausgegraut mit Verweis auf „Modelle & Daten“. Der Hinweis sagt, wann
   gefüllt wird („Lücken füllen“, Kugel als 2 : 1). An `MergeSaveOptions.UseInpaintModel` geht der Haken nur mit geladenem Modell.
4. **Gemerkt** wird jede Wahl einzeln über `RememberChoicesAsync` (nur dieser Schlüssel); Werte aus dem Rezept („Neu berechnen…“ übernimmt
   jetzt auch Format und Größe, `MergeStart.Format/Size`) sind keine neue Wahl. **Fertig-Ansicht:** Zeilen „Format“ („TIFF · 16 bit“, „JPEG
   · 8 bit (gerechnet mit 16 bit)“) und „Quelle“ (Leseweg je Quelle). „Mit Hugin rechnen“ steht ausgegraut als „kommt später“ (Teil C).
   Bedienung: alle Wahlen sind `RadioButton`/`CheckBox` mit `AutomationProperties.Name` bzw. `AutomationId`, per Tab und Pfeiltasten
   erreichbar; Größen nennen ihren Grund auch im Namen („…, nicht wählbar“).
5. **Einstellungen › Zusammenfügen:** Vorauswahl Quelle, Format und Größe in der Karte „Panorama“; Zustand der Raw-Bilderweiterung aus der
   Prüfung des Rechen-Prozesses (`MergeAvailability.RawCodec/RawCodecVersion`: „vorhanden · Version …“, „fehlt“ mit Microsoft Store,
   „unbekannt“). **Fehler gefunden und behoben (seit 0.5.56):** das Speichern der Seite schrieb `merge.source/format/size` mit den
   Standardwerten zurück (der Datensatz kannte die neuen Felder nicht) — jede Änderung auf der Seite setzte die Vorauswahl des Fensters zurück.
   Außerdem überschreibt die Seite nicht mehr, was das Fenster inzwischen gemerkt hat (Quelle, Format, Größe, Farbe kräftiger, Kugel-Form):
   diese Schlüssel schreibt sie nur, wenn sie sie selbst geändert hat (Abgleich mit dem gespeicherten Stand vor jedem Speichern; dieselbe
   Regel wie 0.5.48 „nur dieser Schlüssel“ im Fenster).
6. **Probe-Vorschau in der Serien-Leiste** (`GallerySeriesViewModel.Probe.cs`, rechts in der Leiste, 280 px): nur für Panorama-Serien und nur
   **auf Abruf** — wenn die Leiste die Serie zeigt; fertig und passend → nur abgerufen (`GetAsync`), sonst gerechnet (`RequestAsync`). Eine
   andere Serie bricht die laufende Rechnung ab. Zustand rechnet (Ring) / bereit (Bild, „aus 24 von 26 Vorschaubildern — ungefähr“) / geht
   nicht (Grund des Dienstes, „Probe-Vorschau rechnen“). Das Bild wird abseits des UI-Threads ohne Dateisperre geladen. Die Leiste folgt
   `Changed` (Background-Priorität); weil ein Ereignis verspätet ankommen kann, gilt ein „rechnet“ nur, wenn der Dienst es noch so sieht
   (sonst überholte es ein schon gezeigtes Bild). Vorrang, Threads und Ablage (im Container der versteckten Bibliothek) regelt der Dienst
   aus Teil A. **Änderung am Dienst:** der Schlüssel der Datei enthält `ChangedAtUtc` nicht mehr — „gesehen“ (beim ersten Öffnen), „Keine
   Serie“ und „wieder“ ändern das Bild nicht, machten die eben gerechnete Vorschau aber ungültig (jedes erste Öffnen rechnete doppelt);
   Signatur, Zahl, Fotos samt Vorschaubild und Aufnahmeart decken jede Änderung des Bildes ab.
7. **Stapel-Dialog:** `SeriesBatchPlan` nennt jetzt die Quelle der Einstellungen und je Serie, ob sie aus RAW gerechnet wird (dieselbe
   Analyse wie im Fenster — Katalog und Dateiköpfe lokaler DNG, nie ein Download; „aus RAW“, sobald eine lesbare Quelle als RAW gelesen wird,
   also auch unter „JPEG“, wenn Fotos nur als RAW vorliegen; eine nicht lesbare Serie zählt nur nicht mit), dazu die Vorauswahl von Format und Größe;
   `SeriesBatchRequest.Format/Size` (null = Einstellungen) gehen in jedes `SaveAsync`. Die Quelle wählt der Dialog nicht (sie hinge je Serie
   an einer neuen Analyse) — sie steht in den Einstellungen. Die Zeitschätzung rechnet für die Fotos der RAW-Serien × 1,4 (Lesen und
   Entwickeln, Nachtrag 0.5.56 Nr. 16).
8. **Lightbox-Info „Zusammengefügt“:** Quelle und Format mit Bit aus dem Rezept. Dafür trägt das Rezept drei neue Felder (`rawSources`: als
   RAW gelesene, eingebundene Quellen, davon `dngSources` mit eigener Entwicklung; `bits`: Genauigkeit der Rechenkette) — gemischt nennt die
   Zeile beide Lesewege. Ältere Rezepte ohne sie gelten als JPEG, 8 bit (bzw. 16 bit nur mit `development`). Kein Schema.
9. **Reste aus Stufe 2:**
   - **Serien im Rechtsklick der Lightbox:** die Lightbox lädt mit der Zeile „Zusammengefügt“ auch die Serie der Datei (`GetMarksAsync`, eine
     kleine Abfrage) und gibt sie dem gemeinsamen Menü — „Serie mit n Fotos zusammenfügen…“ (Ein-Klick über `MergeGalleryActions`), „Serie
     zeigen“ (Lightbox zu, Galerie mit Serien-Leiste), „Keine Serie“ bzw. „Wieder als Serie zeigen“. Für ein Ergebnis gibt es kein erneutes
     „Serie … zusammenfügen“, wohl aber „Serie zeigen“.
   - **Titelkachel nach dem Zusammenfügen ist das Ergebnis** (ändert Nachtrag 0.5.53 Nr. 4): `SeriesSql.CoverIds` nimmt das jüngste
     vorhandene Ergebnis der Serie (`MergedPhotos.SeriesId`, nicht fehlend, nicht abgelehnt), **wenn es im Ordner der Serie liegt** — sonst
     fiele die Serie aus der Seite ihres Ordners (Unterordner „zusammengefügt“, „eine Ebene höher“); dann bleibt das erste Foto. Nur über
     `SeriesId` verknüpfte Ergebnisse zählen (eine freie Auswahl ohne Serie bleibt beim ersten Foto). `GetMarksAsync` liefert für ein
     Ergebnis eine Marke mit `IsResult` — Rahmen und Titelkachel nur in „eine Kachel je Serie“, sonst trägt das Ergebnis nur seine
     Ergebnis-Marke.
   - **Arten und Zustand im intelligenten Album** (`SmartAlbumFilter.Series`: Arten über ihren Namen, Zustand als Text, „eine Kachel je
     Serie“); eine geöffnete Serie wird nicht gespeichert (ihre Id gilt nur bis zur nächsten Erkennung). Unbekannte Arten fallen mit Hinweis
     weg wie andere Begriffe.
   - **Falsch zugeordnete eigene Ergebnis-Datei lösen** (Nr. 11, Vorschlag aus Nachtrag 0.5.53 umgesetzt): „Zuordnung lösen“ in der
     Lightbox-Zeile eines Ergebnisses „extern“ → `ISeriesService.DetachExternalResultAsync`: die `MergedPhotos`-Zeile bleibt als Grabstein mit
     `Tools` = „extern-abgelehnt“, ohne Serie, ohne Quellen. Die Suche nach vorhandenen Ergebnissen überspringt jede Datei mit
     `MergedPhotos`-Zeile, ordnet sie also nie wieder zu; Marke, Lightbox-Info, Titelkachel und abgeleiteter Zustand lesen den Grabstein
     nicht — die Serie ist sofort wieder offen. Als Foto zählt die Datei wieder ganz: Stufe A der Erkennung und „Zur Serie hinzufügen“
     lassen nur echte Ergebnisse aus (`Tools` ≠ „extern-abgelehnt“). Kein Schema; „Neu aufbauen“ trägt den Grabstein mit dem Ergebnis über die Pfade mit. Nur Ergebnisse „extern“
     lassen sich lösen (eigene Lumora-Ergebnisse nimmt Rückgängig bzw. der Papierkorb zurück).
10. **Rauchtest** (`SmokeScenario.MergeRaw.cs`, vor „Versteckte Bibliothek“): drei Ausschnitte der gezeichneten Szene als DNG und als JPEG
    daneben, eingelesen; Fenster aus den JPEG: Automatisch → RAW (16 bit, Filmstreifen = die DNG), Wechsel auf JPEG (8 bit) und zurück, TIFF
    16 bit, Größen, Speichern → TIFF 48 bit neben dem ersten Einzelbild, Quellen unverändert, Katalog mit den drei DNG verknüpft, Rezept mit
    `format`/`rawSources`/`bits`, Lightbox-Info, Rückgängig; Vorauswahl danach wie vorher. **Der DNG-Schreiber** (`SmokeDngWriter`) liegt im
    Rauchtest-Code von `Lumora.Wpf`: der Rauchtest läuft in Lumora.exe und erreicht `SyntheticDng` im Testprojekt nicht, und in
    `Lumora.Imaging`/`.Protocol` wäre er Produktivcode, den keine Funktion braucht (Abweichung vom Hinweis in Nachtrag 0.5.56 Nr. 14, der
    einen DNG-Schreiber im App-Code vermeiden wollte — er bleibt auf den Rauchtest beschränkt, ≈ 180 Zeilen, nur Little Endian, ohne
    Opcodes).
11. **UI-Rundgang** (`SmokeUiTour.Stage3.cs`, `LUMORA_UI_TOUR=stage3`): an einer Katalog-Kopie in eigenem `LUMORA_APPDATA` — Serien-Leiste
    mit Probe-Vorschau einer DNG-Drohnen-Serie, Fenster mit derselben Serie (nur Vorschau, verworfen), Stapel-Dialog (nur geplant),
    Einstellungen, je hell und dunkel; Hintergrund-Aufgaben ruhen währenddessen; Vorauswahl danach zurück. Die Fotos werden nur gelesen.
    Bilder und Messdatei außerhalb des Repos (`werkzeuge\runs\stufe3-teilb-bilder`).
12. **Messung** (UI-Rundgang, Herberts PC, Debug-Build, Kopie seines Katalogs; eine offene Kugel-Serie aus 26 DNG; Hintergrund pausiert;
    Lauf 2 ist der letzte Rundgang nach allen Korrekturen, seine Zahlen stehen in `werkzeuge\runs\stufe3-teilb-bilder\messung.txt`;
    Lauf 1 ist der Rundgang davor mit demselben Ablauf):

    | Messung | Lauf 1 | Lauf 2 |
    |---|---|---|
    | Probe-Vorschau bis „bereit“ (Vorschaubilder entstanden erst beim Öffnen der Serie), Bild 2 265 × 507 (1,15 MP) | 19,3 s | 21,4 s |
    | Scrollen der geöffneten Serie, 26 Kacheln à 320 px, je halbe Fensterhöhe bis zum Rendern, 6 Durchgänge abwechselnd — ohne Probe-Vorschau | Median 183 ms, längster Schritt 12,8 ms | Median 208 ms, längster Schritt 13,3 ms |
    | dasselbe mit Probe-Vorschau in der Leiste | Median 192 ms (+5 %), längster Schritt 11,8 ms | Median 223 ms (+7 %), längster Schritt 16,6 ms |
    | Fenster: erste Vorschau der Kugel aus 26 DNG (Lesen, Entwickeln auf 1 600 px, Ausrichten), Vorschau 4,9 MP, „speichert mit 16 bit (RAW)“ | 40 s | 44 s |
    | Größen (Spitze geschätzt 8,2 GB): Voll 26 977 × 6 107 (165 MP), 16K 16 384 × 3 709, 8K 8 192 × 1 854 — alle machbar; TIFF voll ≈ 989 MB, JPEG ≈ 41 MB | 13,2 GB frei | 15,1 GB frei |
    | Stapel-Plan über 35 offene Serien (17 aus RAW, 18 aus JPEG) | 2,0 s (erster Lauf 4,1 s, kalter Datei-Cache) | 2,0 s |

    Die Probe-Vorschau liegt in der Leiste über der Liste; sie wird beim Scrollen nicht neu gezeichnet. Ihr Aufschlag (+9 bzw. +15 ms im
    Median) ist kleiner als die Schwankung zwischen den beiden Läufen ohne sie (183 → 208 ms); der längste Schritt blieb in beiden Läufen
    bei höchstens 16,6 ms. Bildschirmfotos (Serien-Leiste mit Probe-Vorschau, Fenster mit Quelle, Größe und Format,
    Stapel-Dialog, Einstellungen — je hell und dunkel) außerhalb des Repos.
13. **Mockup 28 nachgezogen** (nicht neu abgenommen): Ansichten 3 (Probe-Vorschau mit Zuständen „rechnet“ und „geht nicht“), 5 (Quelle,
    Ausgabe, Größe, Lücken, Hugin; die Stufe-1-Abweichung „keine Wahl JPEG/RAW“ aus Nachtrag 0.5.47 Nr. 12 fällt weg), 11 (Quelle RAW,
    Format und Bit), 12 (aus RAW, Format, Größe), 14 (Quelle und Format mit Bit), 15 (Vorauswahl, Raw-Bilderweiterung, Hugin „kommt später“;
    die Zeilen „Größe Kugel 360° 16K“ der Standard-Arten entfallen — Abnahme Nr. 11).
14. **Tests:** `MergeStage3UiTests` (Quelle mit Wechsel und neuer Sitzung, gesperrte Wahl mit Gründen, Größen mit Grund und gemerkter Wahl,
    TIFF und Fertig-Ansicht, LaMa, „Neu berechnen…“, Fenster hell/dunkel ohne Binding-Fehler, Einstellungen, Texte), `SeriesStage3UiTests`
    (Probe-Vorschau auf Abruf und über `Changed`, Zwischenspeicher, Stapel-Dialog, intelligentes Album, Ergebnis als Titelkachel,
    Lightbox-Rechtsklick), `GallerySeriesQueryTests` (Titelkachel = Ergebnis im Ordner, Zuordnung lösen, Serien-Filter im intelligenten
    Album); Imaging: Stapel-Plan „aus RAW“ und TIFF aus dem Stapel (`MergeDngServiceTests`), gelöstes Ergebnis beim neuen Erkennen nicht
    wieder zugeordnet (`SeriesIndexServiceTests`).
15. **Selbst-Review** (`code-review` medium im Worktree): acht Befunde, alle behoben — wichtig: ein gemerktes „16K“ über einem kleineren
    Panorama wählte still 8K (jetzt „Voll“, Nr. 2), und der Grabstein „extern-abgelehnt“ sperrte das gelöste Foto aus jeder Serie (jetzt nur
    aus der Ergebnis-Suche, Nr. 9); dazu gemischte RAW-Quellen in der Lightbox-Info (Nr. 8), ChangedAtUtc im Schlüssel der Probe-Vorschau
    (Nr. 6), eine gescheiterte Wahl der Quelle wurde trotzdem gemerkt (Nr. 1), „aus RAW“ im Stapel nach dem Leseweg und die Zeitschätzung nur
    für RAW-Fotos (Nr. 7), die Einstellungsseite überschrieb vom Fenster Gemerktes (Nr. 5).
16. **Offen:** Hugin (Teil C); Abnahme von Stufe 3 bei Herbert (48 Kugel-Sätze im Stapel, Vergleich mit Photoshop, Farbe der eigenen
    Entwicklung — Nachtrag 0.5.56 Nr. 18); die Quelle je Stapel-Lauf ist nur über die Einstellungen wählbar; LaMa weiter nur mit Ersatz-Motor
    geprüft; bekannter Wettlauf im Rauchtest „Ordner in den Papierkorb → Rückgängig“ (`UNIQUE constraint failed: Thumbnails`) unverändert
    (nicht Teil dieses Baus).

## Nachtrag 0.5.58 — Bau Stufe 3 Teil C (Claude; Hugin als Wahl)

Teil C baut die Wahl „Mit Hugin rechnen“ (Abnahme 2026-11-18 Nr. 2) als zweite Umsetzung von `IPanoramaStitcher` und den Eintrag
„Hugin (Panorama-Programm)“ in Modelle & Daten (ADR-0070 Nachtrag 0.5.58). Grundlage ist Hugin 2026.0.0 (Windows-Installationspaket von
SourceForge); eine Entwicklungs-Kopie liegt außerhalb des Repos, nichts davon kommt ins Repo oder ins portable Paket. Entscheidungen beim
Bau, wo der Text oben offen war oder abweicht:

1. **Aufbau:** `Lumora.Imaging/Merge/Panorama/Hugin/` — `HuginPanoramaStitcher` (Sitzung und Rendern) mit dem Ablauf `HuginPipeline`,
   `HuginProcessRunner` (Werkzeuge als eigene Prozesse hinter `IHuginProcessRunner`), `HuginRuntime` (Zustand: bereit / nicht geladen /
   defekt / Pfad ungeeignet / gesperrt), `HuginGeometry` (Bildwinkel, Startlage, Vorschlag der Aufnahmeart, Leinwand), `PtoProject`
   (Hugin-Projekt lesen und schreiben), `HuginPaths`; Registrierung `AddHugin()` in eigener Datei, eine Zeile in `AddImaging`. Hugin wird nie
   eingebunden (GPL) — Lumora startet nur seine Programme. Lesen, Entwickeln und Nachbearbeiten der Bilder bleiben im Hilfsprozess (kein
   OpenCV im Lumora-Prozess): zwei neue Aufträge `PrepareRequest`/`FinishRequest`, Protokoll Version 4. Das Paket lebt in Services
   (`HuginPackageSource`), Imaging kennt nur `IHuginPackage` (Werkzeug-Ordner, Laufzeit-Ordner, Zustand).
2. **Quellen — Abweichung vom Auftrag:** Der Auftrag sah für JPEG eine Arbeitskopie mit ASCII-Namen und nur für DNG die eigene Entwicklung
   als 16-bit-TIFF vor. Gebaut: **alle** Quellen liest der Hilfsprozess mit denselben Lesewegen wie die eigene Kette (EXIF-Drehung aufrecht,
   Farbprofil → sRGB, HEIC/RAW über WIC, DNG über die eigene Entwicklung mit der Entwicklung der Vorschau) und schreibt sie als
   unkomprimiertes TIFF `srcNNN.tif` in den Arbeitsordner — zum Ausrichten mit 3 000 px langer Kante in 8 bit, beim Speichern in voller
   Größe (DNG in 16 bit). Grund: Mit einer JPEG-Kopie dekodierte Hugin selbst — Drehung, Farbraum und Größe wären anders als in der eigenen
   Kette (der Vergleich wäre schief), HEIC und Rohformate fehlten, und die Tonwert-Statistik der Quellen für den Angleich entsteht so im
   selben Lesedurchgang. Kosten: Platz im Temp-Ordner (Kugel-14 beim Speichern ≈ 3,1 GB); die vorbereiteten Quellen werden direkt nach `nona` gelöscht.
   Brennweite (KB) und DJI-Gimbal-Winkel liest der Hilfsprozess aus dem Dateikopf; Lumora schreibt den Bildwinkel daraus ins Projekt (das
   TIFF trägt kein EXIF).
3. **Ausrichten** (einmal je Vorschau-Sitzung; `cpfind` halbiert intern auf ≈ 1 500 px, die Arbeitsgröße der eigenen Kette): Projekt mit
   Bildwinkel aus der KB-Brennweite (ohne Angabe 28 mm, Hinweis „focal-estimated“), Objektive je (Breite, Höhe, Bildwinkel) verbunden; mit
   Gimbal-Winkeln die Startlage (Gier relativ zum ersten Foto, Nick, Roll). `cpfind` mit Gimbal `--prealigned --celeste` (nur Nachbarn der
   bekannten Lage, Wolken ausgeblendet — Drohnen-Himmel), sonst `--multirow`; dann `cpclean`, `linefind`, nur die größte zusammenhängende
   Gruppe (wie die eigene Kette), ohne Gimbal `autooptimiser -p` (paarweise Startlage), dann `autooptimiser -a -l -s`, zweimal Ausreißer über
   das ganze Panorama entfernen (`cpclean -w -s`) und nachoptimieren — eine Runde, nach der ein Foto keine Verbindung mehr hätte, wird
   verworfen (in einer Kette fielen sonst ganze Teile weg); bleibt die Gruppe trotzdem nicht ganz, zählt die größte — Belichtung, Weißabgleich
   und Vignettierung (`autooptimiser -m`) **getrennt** auf der fertigen Lage. Abweichung vom ersten Entwurf (`-a -m -l -s` in einem Schritt):
   so kippte die Lage bei den synthetischen Prüfbildern (Nick −90°, Restfehler 17–150 px) und `-m` scheiterte („no overlapping points“) —
   jetzt ist ein Scheitern von `-m` geduldet (dann ohne Hinweis „photometric“). Ohne Brennweite werden Bildwinkel und Verzeichnung
   mitoptimiert, aber nur übernommen, wenn der Restfehler sinkt und der Bildwinkel zwischen halbem und doppeltem Startwert bleibt (sonst
   schrumpfte er bei schmalen Schwenks auf 0,2°). **Restfehler** aus `checkpto` (Mittel, Streuung, Maximum der Kontrollpunkt-Abstände; sein
   Rückgabewert ist die Zahl getrennter Gruppen, daher kein Fehler): Median ≈ Mittel, 90 % ≈ Mittel + 1,28 σ, auf volle Auflösung
   umgerechnet — Hugin meldet keinen Median. Schwellen der Prüfung wie die eigene Kette (0,35 % bzw. 1,2 % der Diagonale), dazu „weniger als
   ⅔ der Fotos“. Keine Wiederholung mit anderem Zufall wie in der eigenen Kette — `cpfind` wählt die Kontrollpunkte mit
   Zufall (Kugel-14 zweimal: 1 598 bzw. 1 589 Punkte, gleiches Bild), ein zweiter Lauf kostet bei Drohnen-Sätzen aber Minuten; eine neue
   Vorschau-Sitzung richtet neu aus. Quellen bis 1 600 px lange Kante sucht `cpfind` in voller Größe (`--fullscale`), größere halbiert es
   wie vorgesehen. Anlass für beides (verworfene Ausreißer-Runde, volle Größe): in der ganzen Imaging-Suite schlug der Integrations-Test
   mit echtem Hugin in drei von fünf Läufen fehl („zu viele Fotos überlappen nicht“ — zwei der fünf 800-px-Ansichten fehlten; einzeln
   immer grün). Ursache nicht nachgewiesen (der Zufall von `cpfind`, ein schwach verbundenes Paar); die Läufe danach in Nr. 14.
4. **Zusammensetzen:** `pano_modify` (Projektion, Bildwinkel `AUTO`, Leinwand `AUTO`, Zuschnitt `AUTOOUTSIDE`; Perspektive und Vertikal
   zentriert), Leinwand im Maßstab der Größe, `nona` (TIFF-Ebenen, LZW; ohne „Belichtung“ `--ignore-exposure`), `enblend` (Ausschnitt `-f`,
   rundum `-w`, LZW). **Aufnahmearten:** Automatisch → der Vorschlag der Ausrichtung (mit den Gimbal-Winkeln, Regeln wie
   `PanoComposer.Suggest`); Kugel 360° → equirektangular (Horizontstreifen; 2 : 1 nur, wenn die Leinwand rundum geschlossen ist, sonst Streifen
   mit Hinweis), Zylinder → zylindrisch, Höhe auf ±55° begrenzt (Hinweis), Perspektive → geradlinig bis 160° Bildwinkel (darüber Meldung mit
   Rat), Vertikal → transversal-Mercator. **„Nur verschieben“** ist mit Hugin ausgegraut mit Grund (Hugin rechnet immer mit
   Kamera-Drehungen); im Stapel wird es für Hugin zu „Automatisch“.
5. **Nachbearbeitung durch Lumora** (im Auftrag zu entscheiden): Hugin liefert nur das überblendete Panorama mit Deckung (RGBA). Zuschnitt
   aus der Deckung (gerade Kanten ohne ungedecktes Pixel; Kugel als Streifen höchstens 80° mit dem Horizont bei 42 % bzw. 2 : 1 mit
   gefülltem Zenit/Nadir), Lücken füllen (eigene Füllung bzw. LaMa), Tonwert-Angleich an die Quellen, „Farbe kräftiger“, Größe, JPEG/TIFF 16
   bit, Prüfung vor dem Speichern, EXIF/GPano und Rezept macht der Hilfsprozess mit denselben Bausteinen wie die eigene Kette. Grund: Jede
   Wahl im Fenster wirkt mit beiden Werkzeugen gleich, beide Ergebnisse bestehen dieselbe Prüfung und sind vergleichbar; Hugins Zuschnitt
   `AUTOOUTSIDE` liefert nur die Leinwand. Hugin behält, was es selbst kann: Belichtungsausgleich der Quellen untereinander (`-m`) und
   Nähte/Überblenden (`enblend`); die eigene Nahtsuche und Geisterbild-Entfernung laufen mit Hugin nicht.
6. **Vorschau und Speichern:** Die Vorschau-Sitzung richtet einmal aus und setzt beliebig oft zusammen (bis zu den Vorschau-Pixeln); ändern
   sich nur Tonwert-Angleich oder „Farbe kräftiger“, bleibt das Hugin-Panorama und wird nur neu fertiggestellt. Ein Wechsel des Werkzeugs
   startet eine neue Vorschau-Sitzung. Speichern ist ein frischer Lauf aus dem Projekt im Rezept (keine zweite Ausrichtung; die Bilder werden
   auf volle Größe umgerechnet), Quellen in voller Auflösung; das große Panorama löscht der Hilfsprozess nach dem Lesen. Größe, JPEG-/TIFF-
   Kante und 4 GiB wie die eigene Kette; die Speichergrenze schätzt `PeakBytes` (`enblend`, geeicht an Nr. 13). Fortschritt je Schritt
   (`cpfind` „Analyzing image“, `nona` „remapping“) mit eigenen Anteilen für Hugin; Schrittliste beim Speichern Laden · Verzerren ·
   Überblenden · Fertigstellen · Schreiben, jeweils „(Hugin)“.
7. **Prozesse:** ohne Fenster, Eingabe geschlossen, Arbeitsordner und `TEMP`/`TMP` im Temp-Ordner des Katalogs (versteckte Sitzung: im
   Container), Laufzeit-Bibliotheken des Pakets vorn im Suchpfad, Threads über `OMP_NUM_THREADS` und `--ncores`. Standardausgabe (höchstens
   1 MB) für Fortschritt und Ergebnis, Fehlerausgabe nur auf Debug ins Protokoll (sie kann Pfade enthalten), sonst nur Werkzeug und Dauer.
   Zeitgrenze je Werkzeug nach der Zahl der Fotos (z. B. `enblend` beim Speichern 30 + 2 × n Minuten); Abbrechen und Zeitgrenze beenden den
   ganzen Prozessbaum. Jeder Aufruf läuft in einem eigenen **Windows-Auftrag** (Job Object mit `KILL_ON_JOB_CLOSE` und
   `DIE_ON_UNHANDLED_EXCEPTION`): Kindprozesse enden mit, ein Absturz erzeugt keinen Windows-Fehlerbericht. „Nebenbei“ (weniger als alle
   Kerne, etwa nach „Im Hintergrund weiterrechnen“ oder im Stapel) läuft mit niedriger Priorität — auch der gerade laufende Prozess; zurück im
   Vordergrund wieder normal.
8. **Pfade:** Die Hugin-Werkzeuge öffnen Dateien über die ANSI-Codepage des Systems und schreiben absolute Pfade ins Projekt — ein Ordner mit
   Zeichen außerhalb (Emojis) ist für sie unerreichbar (beim Bau gesehen: `cpfind` „Unable to open file“). Lumora gibt ihnen nur
   werkzeugtaugliche Ordner (`HuginPaths.ToolSafe`: darstellbar in der Codepage des Systems laut `GetACP`, sonst der kurze 8.3-Name desselben
   Ordners), die Quellen heißen `srcNNN.tif`; geht beides nicht, ist Hugin mit Grund gesperrt („Pfad ungeeignet“).
9. **Versteckte Bibliothek** (Punkt 13): Hugin ist **erlaubt**. Beleg: native Prüfung außerhalb des Claude-Containers mit allen Werkzeugen
   samt Celeste und `enblend`, `TEMP`/`TMP` auf den Arbeitsordner — danach keine neue Datei mit Hugin-Bezug in AppData (Local, Roaming,
   LocalLow), Dokumente, ProgramData und Temp, kein neuer Schlüssel unter `HKCU\Software` und keiner mit Hugin-Namen. Ein Absturz schreibt
   dank Nr. 7 keinen Bericht. Der Arbeitsordner liegt im Temp-Ordner der Sitzung (Container) und wird nach Sitzung bzw. Speichern gelöscht —
   erst nach dem Ende des Hilfsprozesses, der das Panorama noch offen haben kann; bleibt etwas gesperrt, räumt die Aufräumrunde des
   Temp-Ordners es weg. Die Sperre bleibt als Schalter (`HuginPanoramaStitcher.AllowedInHiddenLibrary`, Zustand „gesperrt“).
10. **Paket** (ADR-0070 Nachtrag 0.5.58): Gruppe „Programme“ in Modelle & Daten, Installationspaket mit fester Größe und SHA-256, Laden nur
    nach Bestätigung, SourceForge-Weiterleitungen, eine Webseite statt der Datei bricht mit Grund ab; Verwaltungs-Entpacken (`msiexec /a`,
    keine Installation, keine Verknüpfungen) in einen Nebenordner, Werkzeug-Prüfung, dann an den Platz; „Entfernen…“ räumt alles weg.
    `LUMORA_HUGIN_DIR` gibt für Entwicklung und Tests einen fertigen `bin`-Ordner vor.
11. **Oberfläche:** Fenster mit Bereich **Werkzeug** ganz oben rechts — Haken „Mit Hugin rechnen · Hugin 2026.0.0“, ohne Hugin ausgegraut mit
    Grund und „Modelle & Daten…“ (öffnet die Einstellungen dort); der Zustand wird beim Aktivieren des Fensters neu geprüft (ohne den
    entpackten Ordner zu durchlaufen). Die Wahl wird gemerkt (`merge.tool`), ein Wechsel startet eine neue Vorschau-Sitzung. Fertig-Ansicht und
    Lightbox-Info: Zeile „Werkzeug“ („Hugin 2026.0.0“ bzw. „Lumora (eigene Kette)“). Einstellungen › Zusammenfügen: Vorauswahl „Werkzeug“
    (Lumora / Hugin, Hugin nur wählbar, wenn bereit) und Zeile „Hugin (Panorama-Programm)“ mit Zustand und „Modelle & Daten…“. Stapel-Dialog:
    Zeile „Werkzeug“ aus der Vorauswahl; ist Hugin nicht bereit, rechnet die eigene Kette (mit Grund); Zeitschätzung × `HuginFactor`.
    Mockup 28 nachgezogen (Ansichten 5, 15 und 17; nicht neu abgenommen).
12. **Rezept:** `tool`, `toolVersion` und `alignment.hugin` (das optimierte Projekt ohne Pfade und Kontrollpunkte, Bilder `srcNNN.tif`, dazu
    die eingebundenen Quellen, Zahl der Kontrollpunkte, Restfehler, Celeste); „Neu berechnen…“ rechnet wieder mit Hugin. `MergedPhotos.Tools`
    = `merge:panorama+hugin`. Kein Schema.
13. **Messung** (Herberts PC, Release-Build, `Lumora.PerfTests stufe3-hugin`, volle Auflösung, JPEG, alle Kerne, Katalog-Kopie; Fotos nur
    gelesen, Ausgabe außerhalb des Repos in `werkzeuge\runs\stufe3-hugin`; je Satz eigene Kette und Hugin nacheinander, nichts parallel).
    Sätze: Kugel-14 und Zylinder-1 (Drohne, 26 bzw. 21 DNG, eigene Entwicklung 16 bit — wie Nachtrag 0.5.56 Nr. 17), Handy-3 aus Spike 20
    (46 JPEG hochkant, freihändig 360°, Felsen in 1–3 m; Aufnahmeart Zylinder). „Ausrichten“ = Lesen + Ausrichten der Vorschau-Sitzung,
    „Speichern“ = frischer Lauf in voller Auflösung bis zur fertigen Datei; Speicherspitze = Summe aller Lumora- und Hugin-Prozesse. Gemessen
    vor den letzten Korrekturen aus Selbst-Review und Testläufen (Nr. 3, 16) — keine davon greift bei diesen Sätzen (Aufnahmeart fest
    gewählt, Quellen 3 000 px, alle Fotos eingebunden).

    | Satz | Werkzeug | Ausrichten | Vorschau | Speichern | Speicherspitze | Ergebnis | Datei | Prüfung | Restfehler | ΔE zu Photoshop |
    |---|---|---|---|---|---|---|---|---|---|---|
    | Kugel-14 | eigene Kette | 20,2 s | – | 98,0 s | 7,17 GB | 27 132 × 6 149 (167 MP) | 40,3 MB | bestanden | Median 1,9 px | 4,23 |
    | Kugel-14 | Hugin | 290,6 s | 49,5 s | 1 557,7 s | 12,55 GB (enblend 12,37; beim Ausrichten cpfind 7,80) | 27 152 × 6 034 (164 MP) | 39,7 MB | bestanden | ≈ 1,9 px (max 8,4), 1 589 Punkte | 4,18 |
    | Zylinder-1 | eigene Kette | 20,4 s | – | 102,7 s | 6,59 GB | 17 116 × 6 656 (114 MP) | 16,5 MB | bestanden | Median 3,9 px | – |
    | Zylinder-1 | Hugin | 177,0 s | 25,9 s | 634,5 s | 8,33 GB (cpfind 7,87; enblend 7,66) | 17 432 × 6 153 (107 MP) | 15,0 MB | bestanden | ≈ 2,1 px (max 7,3), 1 063 Punkte | – |
    | Handy-3 | eigene Kette | 33,3 s | – | 136,5 s | 4,55 GB | 19 660 × 4 995 (98 MP) | 23,6 MB | bestanden | Median 3,1 px | 6,42 |
    | Handy-3 | Hugin | 258,3 s | 77,0 s | 1 015,7 s | 3,68 GB (enblend 3,50; cpfind 3,06) | 19 374 × 5 469 (106 MP) | 26,9 MB | bestanden | ≈ 3,9 px (max 22,3), 2 230 Punkte | 9,49 |

    **Wo die Zeit bleibt (Hugin):** Ausrichten — `cpfind` 211 s (Kugel-14, mit Celeste), 128 s (Zylinder-1), 42 s (Handy-3, ohne Celeste);
    Belichtung (`-m`) 38 s bzw. ≈ 140 s (Handy-3). Speichern — `enblend` 1 378 s (Kugel-14, Leinwand 27 152 × 9 503 = 258 MP), 514 s
    (Zylinder-1), 922 s (Handy-3); `nona` 129 / 81 / 79 s; Vorbereiten + Fertigstellen 51 / 38 / 15 s. `enblend` nutzt im Mittel nur ≈ 1,7
    Kerne (Handy-3: 1 464 s Rechenzeit in 855 s) und überblendet die Fotos nacheinander. Kugel-14 lief zweimal (Lauf 1 teils neben Builds
    und Tests: Speichern 1 512 s, Spitze 12,78 GB — Lauf 2 ohne Last in der Tabelle; Unterschied 3 %).
    **Bild** (Vergleichsbilder 2 400 px, eigene Kette oben, Hugin unten, beschriftet: `vergleich-Kugel-14.jpg`, `vergleich-Zylinder-1.jpg`,
    `vergleich-Handy-3.jpg`, dazu Ausschnitte aus den 3 000-px-Fassungen): in keinem Satz sichtbare Nahtfehler, Versätze oder
    Geisterbilder — weder bei der eigenen Kette noch bei Hugin, auch nicht an den Felsen im Nahbereich von Handy-3 (geprüft in 2 400 bzw.
    3 000 px; die volle Auflösung wurde nicht Pixel für Pixel verglichen). Unterschiede: andere Blickrichtung in der Mitte der Kugel (Hugin rechnet die Gier ab dem ersten Foto), gleicher Inhalt;
    bei Zylinder-1 schneidet Hugin unten knapper (weniger Vordergrund), bei Handy-3 zeigt es oben mehr Himmel (echter
    Zylinder; die eigene Kette rechnet über ±45° mit Mercator-Teilung). Farbe: Kugel-14 gleich nah an Photoshop (ΔE 4,18 zu 4,23), Handy-3
    weiter weg (9,5 zu 6,4).
    **Folgerungen:** Hugin richtet die Drohnen-Sätze mindestens so gut aus (Restfehler gleich bzw. kleiner — Hugin meldet das Mittel, die eigene Kette den Median, also nur grob vergleichbar) und besteht dieselbe Prüfung, braucht aber zum Speichern 6-
    bis 16-mal so lange wie die eigene Kette (Kugel ≈ 26 min statt 1,6 min) und bei der Kugel 1,7-mal so viel Speicher — als Wahl zum
    Vergleich wie vorgesehen, nicht als Standard. **Geeicht:** `PeakBytes` = 50 B (16 bit) bzw. 30 B (8 bit) je Pixel der Leinwand + 300 MB
    (vorher 37,5 bzw. 20 B — die Kugel hätte die Spitze um 2,4 GB unterschätzt); Zeitschätzung `HuginSeconds` aus Vorbereiten, `nona` und
    `enblend` je Leinwand-Megapixel und Foto (trifft die drei Sätze auf höchstens 8 %); `SeriesBatchMerge.HuginFactor` = 12 (gemessen je Foto
    8- bis 21-mal die 3,5 s der eigenen Kette; vorher geschätzt 1,5).
14. **Tests:** Unit — Paket (`HuginPackageTests`: Ersatz-Paket und Ersatz-Entpacker, Prüfsumme, fehlende Werkzeuge → „nicht entpackt“ ohne
    neuen Download, Entfernen, Weiterleitung und Webseite statt Datei über einen kleinen HTTP-Server, Umgebungsvariable). Imaging ohne Hugin —
    `HuginBuildingBlocksTests` (PTO lesen/schreiben, Bilder behalten samt Kontrollpunkten, Geometrie und Vorschlag, `checkpto`, Pfade mit
    Umlaut/Emoji; Prozess-Läufer mit einem Ersatz-Programm: Arbeitsordner, TEMP/TMP, Fehlercode, Zeitgrenze, Abbrechen samt Kindprozess,
    Priorität nebenbei und zurück), `HuginPipelineTests` (Ablauf mit Ersatz-Werkzeugen: Befehlsfolge, nur ASCII und relative Namen,
    Rezept, Abbrechen, Werkzeug-Fehler als verständliche Meldung, gesperrt ohne Hugin, „Nur verschieben“), `HuginFinishTests`
    (Vorbereiten in einem Ordner mit Umlaut und Emoji, gerade Kanten in 16 bit, zu niedriger Zuschnitt, Kugel als Streifen und als 2 : 1,
    Streifen-Grenze), Vorauswahl im Stapel und gemerkte Wahl; mit echtem Hugin nur bei gesetztem `LUMORA_HUGIN_DIR`
    (`HuginIntegrationTests`: Schwenk aus fünf gezeichneten Ansichten in einem Ordner „Schwenk Ü 😀“ — Vorschau, Umschalten der Aufnahmeart ohne neue Ausrichtung, nur Farbe ohne neues Zusammensetzen, Speichern in voller Auflösung, Rezept ohne Pfade, Arbeitsordner aufgeräumt). WPF —
    `MergeHuginUiTests` (Haken ausgegraut mit Grund und Verweis, wählbar mit Hugin, Wechsel = neue Sitzung und gemerkt, „Nur verschieben“
    gesperrt, Fertig-Ansicht „Werkzeug“, Einstellungen, Stapel-Dialog). Angepasst: `HiddenCatalogTests` (Hugin steht in der Paketliste, aus
    dem normalen Modellordner), der Ersatz-Dienst in `SeriesBatchYieldTests` liefert Einstellungen (der Stapel liest die Vorauswahl des
    Werkzeugs). **Testlauf entzerrt:** Die Hugin-Klassen sowie `ImagingWorkerProcessTests` und `SeriesIndexServiceTests` laufen in der
    Sammlung `SoloTestCollection` allein nach den übrigen, und das Imaging-Testprojekt startet mit mehr Threads im Pool (`TestThreadPool`) —
    parallel zu den rechenstarken Klassen kippten in den Prüfläufen zwei Fristen-Tests des Hilfsprozesses (Absturz nach 0,3 s,
    Abbruch-Frist 1 s) und zwei Tests der Serien-Erkennung (sie hielt den lokalen Testordner für offline: Erreichbarkeit über `Task.Run`
    mit 1 s Grenze) — einzeln immer grün. Einmal kippte außerdem `SeriesProbePreviewTests.Geaenderte_Serie_macht_ungueltig_und_entfernte_
    wird_aufgeraeumt` (danach in neun Läufen grün; nicht weiter verfolgt). **Prüfläufe vor dem Commit** (nacheinander, nach allen
    Korrekturen): Build ohne Warnung; Unit 1 819 grün, 4 übersprungen (vorher 1 810); Imaging ohne Hugin 169 grün, 1 übersprungen (der
    Integrations-Test), mit `LUMORA_HUGIN_DIR` zweimal 170 grün (vorher 144); WPF zweimal 1 474 grün, 9 übersprungen (vorher 1 467);
    Rauchtest Nr. 15.
15. **Rauchtest:** neuer Schritt „Zusammenfügen mit Hugin“ nach „Zusammenfügen aus RAW“ — drei gezeichnete Ansichten als JPEG mit
    Brennweite im EXIF. Der Pflichtlauf läuft **ohne** Hugin (so startet jeder Rechner): Haken ausgegraut mit Grund und Verweis, gerechnet
    hat die eigene Kette, Einstellungen „nicht geladen“, Modelle & Daten zeigt „Hugin (Panorama-Programm)“ unter „Programme“ als „nicht
    geladen“ mit GPL und Version. Zusätzlich lief ein zweiter Rauchtest **mit** Hugin über `LUMORA_HUGIN_DIR` auf die Entwicklungs-Kopie
    (Vorschau, „Nur verschieben“ gesperrt, Speichern, Fertig-Ansicht, Katalog `merge:panorama+hugin`, Rezept, Rückgängig). Entscheidung: die
    Umgebungsvariable statt eines ins AppData des Laufs kopierten Pakets — sie ist der vorgesehene Entwicklungsweg derselben Paket-Quelle
    (Zustand „geladen, über eine Umgebungsvariable vorgegeben“), schreibt nichts ins AppData und kopiert keine 185 MB; Laden, Prüfen und
    Entpacken des Pakets decken die Unit-Tests mit Ersatz-Paket ab, das echte `msiexec /a` lief einmal beim Anlegen der Entwicklungs-Kopie.
    Ergebnis (je eigenes `LUMORA_APPDATA`, frische Kopie der Testbibliothek): ohne Hugin 66 OK, 0 FAIL, 0 Binding-Fehler, kein ERR; mit
    Hugin 66 OK, 0 FAIL (Vorschau „Perspektive (automatisch)“ 2,2 MP in 7,1 s, gespeichert 2 618 × 848) — ein erster Lauf mit Hugin hatte
    65 OK und 1 FAIL in „Orte: GPS lesen und setzen“ („Datei ist in Verwendung“ beim Schreiben des Ortes, nicht Teil dieses Baus;
    im Lauf ohne Hugin und in der Wiederholung grün).
16. **Selbst-Review** (`code-review` medium im Worktree): neun Befunde, alle behoben — wichtig: bei „Automatisch“ verlor das Zusammensetzen
    die Gimbal-Winkel des Vorschlags (eine Drohnen-Kugel konnte als Zylinder kommen, während das Fenster „Kugel 360°“ vorschlug); die
    Prüfung der Codepage las die Kultur des Lumora-Prozesses statt der Codepage des Systems (jetzt `GetACP`, UTF-8 als System-Codepage
    erlaubt alles); ein Werkzeug, dessen Kindprozess die Ausgabe offen hält, endete mit einer rohen Zeitüberschreitung (jetzt mit dem
    Gelesenen weiter); ein gescheiterter Start ließ Arbeitsordner und Hilfsprozess zurück; nach Abbrechen beim Speichern blieb der
    Arbeitsordner, weil der Hilfsprozess das Panorama noch offen hatte (jetzt erst Hilfsprozess beenden, dann löschen). Dazu: Priorität kam
    nach „nebenbei“ nicht auf normal zurück, jedes Aktivieren des Fensters durchlief den entpackten Ordner (jetzt Zustand ohne Platzbedarf),
    veralteter Kommentar zur Sperre in der versteckten Bibliothek, Registrierung in eigene Datei `HuginServiceCollectionExtensions`. Aus den
    Prüfläufen danach: der Stapel liest die Einstellungen nur noch, wenn kein Werkzeug vorgegeben ist; Ausreißer-Runden trennen keine Fotos
    mehr und kleine Quellen sucht `cpfind` in voller Größe (Nr. 3).
17. **Abweichungen vom Auftrag** (zusammengefasst): alle Quellen bereitet der Hilfsprozess als TIFF vor, nicht nur die DNG (Nr. 2);
    Ausrichten und Belichtung getrennt optimiert statt `-a -m -l -s` in einem Schritt (Nr. 3); der Rauchtest mit Hugin nutzt
    `LUMORA_HUGIN_DIR` statt eines Pakets im AppData des Laufs (Nr. 15); Mockup 28 zusätzlich in Ansicht 17 nachgezogen (Hugin in der
    versteckten Sitzung erlaubt); Hugin- und zeitkritische Testklassen laufen allein (`SoloTestCollection`, Nr. 14).
18. **Offen:** Abnahme von Stufe 3 (Teile A–C) bei Herbert, für Hugin vor allem das Urteil Zeit gegen Ergebnis (Nr. 13). **Tempo:**
    `enblend` bestimmt die Dauer — zwei Hebel, nicht gebaut: die Leinwand vor dem Überblenden auf den 80°-Streifen der Kugel beschneiden
    (Kugel-14: ≈ 35 % weniger Pixel; der Streifen hängt aber an der Deckung, die erst nach dem Überblenden bekannt ist) oder `verdandi`
    (liegt in Hugin bei, schneller, einfachere Nähte) als Wahl. **Speicher beim Ausrichten:** `cpfind` braucht bei 21–26 Drohnen-Fotos bis
    7,9 GB; die Vorschau prüft vorher keinen Speicher (auf Rechnern mit 16 GB knapp). Blickrichtung der Kugel (Hugin: erstes Foto in der
    Mitte) weicht von der eigenen Kette ab. „Lücken mit LaMa füllen“ nimmt mit Hugin denselben Weg wie die eigene Kette (Ausschnitte exportieren,
    füllen, zurückspielen), ist mit Hugin aber nicht eigens getestet. Die Hugin-Version ist fest (2026.0.0); eine neue braucht eine neue Paket-Definition.

## Nachtrag 0.5.59 — Befunde der Prüfung von Stufe 3 (Claude; Bildfehler der eigenen Entwicklung, 50 Befunde)

Drei unabhängige Prüfer haben Stufe 3 (0.5.56–0.5.58) gelesen; ihre 50 Befunde (W Oberfläche, S Imaging/Services, H Hilfsprozess) und
Herberts zwei sichtbare Bildfehler sind hier abgearbeitet. Jeder Befund wurde am Code nachgeprüft; die mit „unsicher“ markierten durch
Ausführen geklärt. Messbilder, Zahlen und Vorher/Nachher-Bilder außerhalb des Repos (`werkzeuge\runs\stufe3-fix`).

### 1. Sonne als harte Scheibe, lila Säume am Horizont

**Befund an den Rohwerten** (eigenes Messwerkzeug über die Entwicklung einzelner DNG, Kugel-14 und Kugel-15; nur lesend): Der gemeinsame
Weißabgleich der Drohne multipliziert Rot mit 3,07 und Blau mit 1,73 (Grün 1) — im Gegenlicht sättigt daher zuerst Grün, dann Blau, Rot
zuletzt (Kugel-15, Bild mit der Sonne: 3,6 Mio. gesättigte Grün-Stellen von 10 Mio., 1,6 Mio. Blau, 0,1 Mio. Rot). Drei Ursachen, alle in der
Lichter-Rekonstruktion bzw. der Kette, keine im Zusammenfügen:

1. **Magenta-Ring, lila Säume:** Ein gesättigtes Grün wurde, solange Blau ungesättigt war, nur aus Blau geschätzt — mit dem Verhältnis G/B des
   hellen, ungesättigten Himmels ringsum (≈ 0,70). Im Schein um die Sonne und im Dunst über dem Horizont ist das Licht aber weißer, Rot ist
   im Verhältnis höher (R/B 0,62 statt 0,53): das geschätzte Grün lag zu niedrig, der Farbton kippte nach Magenta/Lila. Belegt am Ring von
   Kugel-14 (Bild 7): genau die Zone, in der Grün gesättigt und Blau es nicht ist; a* +7…+9, Farbton 285–288° gegen 271° im Himmel.
2. **Lila Kuppeln über den Bergen** (Kugel-15 links, Bilder 12–14): Wo Grün und Blau sättigen, blieben beide auf ihrer Kappung stehen (die
   Schätzung aus Rot lag darunter, weil das Verhältnis der Umgebung dort von Bergen und Dunst stammte) — ihr Verhältnis ist dann ein Zufall
   der Weißabgleich-Faktoren (1 : 1,73), mit dem echten Rot entsteht Lila.
3. **Harte Scheibe ohne Schein:** Im Schein der Sonne liegt das Licht bis zum Dreifachen über der Sättigung von Grün (gemessen aus Rot). Die
   Rekonstruktion gab ihm den Farbton des Himmels, die Schulter erhält den Farbton — also gesättigtes Hellblau bis an die Scheibe, und erst wo
   auch Rot sättigt (Rampe 88–98 %), sprang der Pixel nach Weiß: eine Kante über wenige Pixel. Die Scheibe selbst kam weiß aus der
Entwicklung,
   wurde aber im Panorama grau (L* 88): der Belichtungsausgleich der Kette (Photometrie und Blockverstärkung) dunkelte das Sonnenbild ab
   (Faktor < 1) — auch Weiß.

**Ausgeschlossen:** seitliche Farbsäume (WarpRectilinear nutzt die Grün-Ebene für alle) — die Koeffizienten der Drohne verschieben Rot und
Blau gegen Grün in der äußersten Ecke um höchstens 0,5 px, die Säume sind 50–100 px breit; Entmosaiken an harten Kanten — die Säume liegen in
glattem Himmel; eine harte Kappung der Tonkurve — die Schulter ist weich, sie erhält nur den Farbton.

**Lösung** (`DngDeveloper.Reconstruct`, `ToWhite`; `Photometric.KeepWhite`/`WhiteShare`, `BlocksGain`):
- Jeder gesättigte Kanal wird aus **beiden** anderen geschätzt (gewichtetes geometrisches Mittel nach deren Ungesättigtheit) und nur
  angehoben.
- Ein gesättigter Kanal ist nie der schwächste, und ein gesättigtes Grün nie magentastichiger als die Umgebung (mindestens √(R·B) mal dem
  Verhältnis der Umgebung, höchstens 1 — nie grünstichig).
- **Lichter weich nach Weiß:** je weiter der hellste Kanal über seiner Sättigung liegt, desto mehr wird zum hellsten Kanal hin gezogen
  (Farbton im HSV-Sinn bleibt; ganz weiß beim Dreifachen der Sättigung, `WhiteSpan` 2), wo alle drei sättigen ganz. Gemessen **nach** der
  Vignettierungs-Korrektur (GainMap der Liste 3, bei der Drohne bis × 6 in der Ecke) — vor ihr wurde derselbe Himmel in der Bildmitte weißer
  als am Rand, also je Bild Ellipsen (der Fehler aus Nachtrag 0.5.56 Nr. 16). Ein erster Versuch mit `WhiteSpan` 1 machte den Schein zu
  einem weißen Fleck mit Kante.
- **Weiß bleibt Weiß beim Ausgleich:** Photometrie und Blockverstärkung nehmen eine abdunkelnde Verstärkung oberhalb von 95 % (sRGB) weich
  zurück — für alle Kanäle derselbe Anteil aus dem hellsten Kanal (je Kanal hielt sich nur Blau, der helle Himmel kippte ins Violette, so im
  ersten Versuch gemessen: a* +8…+11 um die Sonne). Wirkt in allen Ketten (auch JPEG-Quellen).
- **Nicht geändert:** gemeinsame Belichtung, Schulter, Grundkurve, Tonwert-Angleich — die Helligkeit des Bildes außerhalb der Lichter bleibt.

**Messung** (volle Auflösung, JPEG, Release, Hilfsprozess, nacheinander; vorher = 0.5.58, nachher = 0.5.59; Kennzahlen wie Nachtrag 0.5.56
Nr. 16;
Farbe an festen Stellen der 3 000-px-Fassung bzw. im Ausschnitt; „lila Anteil“ = Pixel im oberen 42 % mit L* > 60, C* > 6, Farbton 280–345°):

| Satz | Fassung | L* | C* | a* | b* | ΔE zu Photoshop | Sonne | Ring bzw. Saum | lila Anteil | Rendern | Spitze |
|---|---|---|---|---|---|---|---|---|---|---|---|
| Kugel-14 | vorher | 42,35 | 33,4 | −2,23 | −8,51 | 4,23 | RGB 224 (L* 89,4) | Ring a* 10,1–11,7, 286–288° | 0,20 % | 98,2 s | 7,13 GB |
| Kugel-14 | nachher | 42,58 | 33,1 | −2,32 | −8,14 | 4,54 | RGB 247 (L* 97,1) | Ring a* 1,1–1,6, 274–275° | 0,07 % | 99,9 s | 7,08 GB |
| Kugel-15 | vorher | 40,75 | 32,1 | −0,86 | −10,94 | 14,89 | RGB 222 (L* 88,4) | rechts a* 8,4 / 287°, links a* 16,1 / 288° | 1,25 % | 105,2 s | 8,29 GB |
| Kugel-15 | nachher | 41,85 | 30,4 | −0,94 | −9,19 | 13,51 | RGB 248 (L* 97,4) | rechts a* 1,0 / 273°, links a* −0,7 / 269° | 0,48 % | 108,2 s | 7,15 GB |

Himmel daneben: 270–271°. Heller wurden nur Sonne, Schein und gesättigter Dunst (Kugel-15: Anteil L* > 90 im Himmel 0,07 → 5,3 %); die
Pixel unter L* 75 bleiben (Mittel 55,9 → 55,4). Die Spitze schwankt von Lauf zu Lauf wie in Nachtrag 0.5.56 beschrieben. Der restliche Hauch
um die Kugel-14-Sonne (a* +1…2) ist der optische Ring der Linse, der auch im Rohbild steht. ΔE Kugel-14 etwas größer (die Lichter werden
weißer, b* weniger blau); Photoshop zeigt an derselben Stelle den Schein ebenso weiß. Bilder (je 2 400 px breit, beschriftet):
`kugel-14-sonne.jpg`, `kugel-14-horizont.jpg`, `kugel-14-gesamt.jpg`, `kugel-15-sonne.jpg`, `kugel-15-horizont-rechts.jpg`,
`kugel-15-horizont-links.jpg`, `kugel-15-gesamt.jpg` (Gesamtbilder mit der Photoshop-Fassung). Hugin bekommt dieselben entwickelten TIFF —
der Fehler war dort derselbe und ist mit derselben Entwicklung behoben (Hugin selbst nicht nachgemessen).

**Tests:** `DngHighlightTests` (Sonne mit weißem Schein aus weißem Licht über einem Himmel, der zuerst in Grün sättigt: kein Pixel mit Grün
unter Rot und Blau, größter Schritt des schwächsten Kanals entlang des Radius unter 20 Stufen, Schein über mehr als 18 px, der Himmel weit
weg bleibt blau; Weißanteil; Weiß bleibt Weiß beim Ausgleich mit Farbton), der bestehende Test „Lichter ohne Farbstich“ besteht unverändert.

### 2. Befunde

| Nr | Ergebnis | Begründung bzw. Änderung |
|---|---|---|
| W1 | behoben | „Neu berechnen…“ übergibt bei einem Rezept ohne Werkzeug „eigene Kette“ statt null (null hieß im Fenster „Einstellung“). |
| W2 | behoben | Die OneDrive-Frage kommt beim Wechsel vor dem Anwenden; „Abbrechen“ lässt Quelle, Filmstreifen und Vorschau stehen und schließt nicht. |
| W3 | behoben | Schätzung wartet auf die erste Vorschau der neuen Sitzung; Zeilen der älteren Größenliste werden ersetzt und haben einen Rückruf. |
| W4 | behoben | Wie entschieden: jeder Wechsel auf Fotos nur in OneDrive fragt neu, die alte Zustimmung gilt nicht weiter. |
| W5 | behoben | Einstellungen prüfen Hugin und Raw-Bilderweiterung neu, sobald der Reiter „Zusammenfügen“ wieder sichtbar wird. |
| W6 | behoben | Wie entschieden: „Voll“ bleibt wählbar mit „wird auf n % verkleinert“ und Grund; nicht still 16K/8K. |
| W7 | behoben | Eine überholte Wahl merkt sich nichts; eine gescheiterte springt auf die zuletzt angewandte Quelle. |
| W8 | behoben | `RefreshHuginAsync` fängt das Abbrechen beim Schließen ab (kein „Unerwarteter Fehler“ aus `Activated`). |
| W9 | behoben | Fällt die gezeigte Serie auf „wartet“ zurück, fordert die Leiste selbst neu an (höchstens zweimal je Serie bis zum nächsten Ergebnis). |
| W10 | behoben | Versionszahl je angewandtem Zustand — ein später geladenes altes Bild wird verworfen. |
| W11 | behoben | Während des Wechsels kein „Vorschau rechnen“ und keine Neuberechnung der alten Sitzung; die neue startet mit allen Optionen. |
| W12 | behoben | Das Werkzeug wird nur vor dem Speichern umgestellt. |
| W13 | behoben | Hinweis, wenn Rezept bzw. Vorauswahl Hugin verlangt, Hugin aber nicht bereit ist. |
| W14 | behoben | Fenster: Hinweis, dass „Nur verschieben“ mit Hugin „Automatisch“ wird; Stapel-Dialog bietet es mit Hugin nicht an (Vorschlag → Automatisch mit Grund). |
| W15 | behoben | LaMa-Bereitschaft wird beim Aktivieren mitgeprüft; eine Wahl des Benutzers bleibt, solange sich die Bereitschaft nicht ändert. |
| W16 | behoben | Dateiname-Beispiel mit der Endung der Vorauswahl (.tif/.jpg), wird beim Format neu gemeldet. |
| W17 | behoben | `Dispose` bricht Downloads aller Gruppen ab (auch Programme, Daten). |
| W18 | behoben | Test über `MergeGalleryActions.RecomputeAsync` mit Rezept ohne Werkzeug. |
| W19 | behoben | Test des Rückwegs (Hugin entfernt → eigene Kette, neue Sitzung) und von `RefreshHuginAsync` mit wechselndem Fake. |
| W20 | behoben | Test über `LightboxViewModel` mit `MergeGalleryActions` und Serien-Dienst (Marke, „Keine Serie“). |
| W21 | behoben | Test ohne eigenes Ergebnis: nach dem Lösen steht die Serie sofort unter „offen“. |
| W22 | behoben | Fake liefert Leseweg und Bits je Quelle; nach dem Wechsel auf JPEG verschwinden DNG- und 16-bit-Angaben. |
| S1 | behoben | „Automatisch“ zählt ein DNG neben einem JPEG nur lokal; Sitzung/Stapel ohne Download-Zustimmung lesen solche Fotos aus dem JPEG; fehlendes DNG ist nicht lesbar. |
| S2 | behoben | = H3; mit echtem Hugin nachgestellt: `nona` bricht mit „uses UINT16 valued pixel, while … uses: UINT8“ ab (Code 1). |
| S3 | behoben | Nicht löschbares fremdes Paket → Abbruch statt Entpacken; „bereit“ nur mit positivem Prüf-Vermerk — Hugin meldet sich deshalb erst nach dem Vermerk (nicht schon nach dem Entpacken, dann hieß es „nicht geprüft“ und danach kam keine Meldung mehr; Selbst-Review). |
| S4 | behoben | Eine Prüfung ohne Raw-Bilderweiterung gilt 30 s, danach wird neu gefragt. |
| S5 | behoben | Zeitüberschreitung eines optionalen Schritts lässt ihn aus (wie ein Fehler), der Lauf geht weiter. |
| S6 | behoben | RAW + JPEG/HEIC/HEIF/TIFF/PNG desselben Stamms ist ein Foto; Geschwister aus dem Katalog mit Vorzug JPEG; jedes Geschwister gehört nur einem Foto (JPEG und TIFF desselben Stamms gewählt bekamen sonst beide dasselbe DNG; Selbst-Review). |
| S7 | behoben | Für „Automatisch“ zählen nur Fotos mit einer nutzbaren (oder nur in OneDrive liegenden) Fassung. |
| S8 | behoben | Siehe Nr. 3: gemessen, Fehlerberichte entstanden; jetzt verhindert (je Prozess), Hugin bleibt erlaubt. |
| S9 | behoben | Schließen wartet bis 10 s auf laufende Werkzeuge, dann erst Ordner löschen; die Aufräumrunde fängt Fehler je Ordner. |
| S10 | behoben | 16 bit nur, wenn eine eingebundene Quelle 16 bit ist; das Rezept nimmt die tatsächlich gerechneten Bits. |
| S11 | behoben | JPEG-/TIFF-Kante und 4 GiB prüft das Fertigstellen am Zuschnitt; vor `nona` nur noch der Speicher. Der Hilfsprozess startet mit `OPENCV_IO_MAX_IMAGE_PIXELS` = 2^34 (OpenCV liest sonst höchstens 2^30 Pixel — ein Hugin-Ergebnis über ≈ 1,07 Gigapixel vor dem Zuschnitt wäre „nicht lesbar“; Selbst-Review). |
| S12 | behoben | Nach dem Beenden von `msiexec` warten; Aufräumen im Fehlerfall verdeckt den Grund nicht; Entfernen/Neu-Entpacken benennt erst um (eindeutiger Name, ein gesperrter Rest sperrt kein weiteres Entfernen) — in Benutzung bleibt alles. |
| S13 | behoben | Prozessbaum-Test verlangt den laufenden Kindprozess im Windows-Auftrag; der Weg ohne kurzen Namen wird immer geprüft. |
| S14 | behoben | Erreichbarkeit der Bibliothek auf eigenem Thread (`LongRunning`) statt im Thread-Pool; Frist bleibt. |
| H1 | behoben | Über 2 GB liest `imread` vom werkzeugtauglichen Pfad; Test belegt, dass der mehrzeilige Puffer scheitert, und erzwingt den neuen Weg. |
| H2 | behoben | GainMap der Liste 2 in Koordinaten der aktiven Fläche (Ursprung 0/0). |
| H3 | behoben | Vorbereiten mit 16 bit: alle Quellen 16 bit (× 257), sobald eine selbst entwickelt wird. |
| H4 | behoben | Speicherschätzung (Hilfsprozess und Lumora) zählt in einer 16-bit-Kette alle Quellen mit 6 Byte je Pixel. |
| H5 | behoben | Mehrere Kameramodelle: Median des Weißpunkts (xy), je Bild zurückgerechnet (`RawDevelopSpec.WhiteXy`); ein Modell wie bisher. |
| H6 | behoben | Jede GainMap der Liste 3 auf ihre Ebenen und Fläche (mehrere Karten multiplizieren sich). |
| H7 | behoben | Jeder Lückenpixel nur einmal überblendet (von der ersten Kachel), Abstand zum Lückenrand über den Kachelrand hinaus. |
| H8 | behoben | Schärfung: Randzeilen eines Streifens aus der ungeschärften Kopie des vorigen. |
| H9 | behoben | Fertigstellen gibt das Panorama in jedem Fehlerfall frei. |
| H10 | behoben | LaMa-Ausschnitte nur bei bestandener Prüfung (Rendern und Fertigstellen). |
| H11 | behoben | Meldungen von `IOException`/`UnauthorizedAccessException` gehen ohne Pfad hinaus: Typ und Grund in eigenen Worten (Datenträger voll, kein Zugriff, in Benutzung, nicht gefunden) bzw. der Windows-Code. |
| H12 | behoben | Kopf-Prüfung: höchstens 65 535 px je Seite, aktive Fläche im Rohbild, Streifen bzw. Kacheln decken das Rohbild und liegen in der Datei. |
| H13 | teilweise | Ergänzt: Liste 2 mit Versatz, drei GainMaps, BGGR/GRBG/GBRG, 8 bit mit Linearisierung, Zeilen-Weg in `ReadFileToMat` (H1). Nicht: Kacheln, Schwarzwert-Versatz — kein Befund dazu, Aufwand im Testschreiber. |
| H14 | behoben | Kanten-Grenze beim Rendern `Math.Min` (nie über der Anfrage); `FinishRequest.MaxEdge` wird jetzt gelesen (S11), dazu `MaxFileBytes`. |
| T | Ursache gefunden, behoben | Siehe Nr. 4. |

### 3. Hugin in der versteckten Bibliothek (S8)

Geprüft nativ außerhalb des Claude-Containers mit einem kleinen Testprogramm statt Hugin (Kindprozess wie bei Lumora: Windows-Auftrag mit
`KILL_ON_JOB_CLOSE | DIE_ON_UNHANDLED_EXCEPTION`, nach dem Start zugewiesen), Abbruch über `abort` (UCRT), `RaiseFailFastException` und
eine Zugriffsverletzung; danach `%LOCALAPPDATA%\Microsoft\Windows\WER`, `%ProgramData%\Microsoft\Windows\WER` und
`%LOCALAPPDATA%\CrashDumps` verglichen und mitgeschrieben. Keine Einstellung des Systems und keine Registry geändert (nur gelesen: WER ist an,
der Schlüssel `LocalDumps` besteht — damit legt Windows für jedes Programm Speicherabzüge an).
- **Nur Auftrag (bis 0.5.58):** in allen drei Fällen ein Bericht `ReportArchive\AppCrash_…` samt Metadaten in `ProgramData\…\WER` und ein
  Speicherabzug von 1,5 MB in `%LOCALAPPDATA%\CrashDumps` — in der versteckten Bibliothek läge dort der Speicher eines Hugin-Werkzeugs (Pfade
  im Container, Bilddaten). Nachtrag 0.5.58 Nr. 7/9 („ein Absturz schreibt keinen Bericht“) war für Fail-Fast falsch; nur ein unbehandelter
  .NET-Fehler blieb ohne Bericht.
- **Auftrag + Fehlerbehandlung `SEM_NOGPFAULTERRORBOX | SEM_FAILCRITICALERRORS`** (nur um den Start in Lumora gesetzt, danach zurück; der
  Kindprozess erbt sie): in allen drei Fällen kein Bericht, kein Abzug, keine Metadaten-Datei — nur leere Merkdateien des WER-Dienstes, die er
  sofort wieder löscht (wie bei jedem Absturz irgendwo im System).
- **Entscheidung:** pro Prozess sicher verhinderbar und so belegt → **Hugin bleibt in der versteckten Sitzung erlaubt**;
  `HuginProcessJob.StartWithoutErrorReports` startet jedes Werkzeug so. Test `Werkzeug_erbt_die_Fehlerbehandlung_ohne_Windows_Fehlerbericht`
  liest die Fehlerbehandlung des laufenden Werkzeugs (`NtQueryInformationProcess`) und prüft, dass Lumora seine eigene behält.

### 4. Schwankender Integrations-Test mit echtem Hugin (T)

Nicht die Last: Er schlug auch einzeln fehl (2 von 10 Läufen), Meldung „großer Restfehler … die Kette ist gekippt“. Ursache: `cpfind` wählt
die Kontrollpunkte mit Zufall — bei denselben fünf Quellen 107–114 Punkte, auch mit einem Kern —, und ohne Gimbal-Startlage landet die
Optimierung mit manchen Punktmengen in einer gekippten Kette (Restfehler 4–64 px statt ≈ 0,3 px nach den Ausreißer-Runden; nachgestellt mit
den gespeicherten Quellen und Projekten). Die Ausreißer-Runden helfen dann nicht, weil eine Runde ein Foto abtrennen würde. **Behoben:**
ohne Gimbal bis zu zweimal neu ausrichten, solange der Restfehler die Prüfung nicht besteht — mit `--ransaciter=10000` (Standard 1 000;
robustere Paare, andere Punkte; mit denselben Einstellungen kam einmal dieselbe Punktmenge wieder). Behalten wird der Lauf mit weniger
Problemen der Prüfung, bei gleich vielen der mit nicht mehr ausgelassenen Fotos und kleinerem Restfehler; scheitert ein weiterer Lauf (zu
wenige Merkmale, Zeitgrenze), bleibt der vorige. Kostet nur im Fehlerfall weitere `cpfind`-Läufe (bei Drohnen mit Gimbal nie). Gemessen
(Test einzeln, echtes Hugin 2026.0.0): ohne Wiederholung 8 von 10 grün; mit einer Wiederholung 11 von 12 (drei schlechte erste Läufe, zwei
behoben — der dritte landete erneut schief, 8,3 → 29,9 px); mit zwei Wiederholungen 15 von 15 (drei schlechte erste Läufe, alle im ersten
weiteren Lauf behoben). Etwa jeder vierte Lauf ohne Startlage kippt, unabhängig vom vorigen — mit zwei Wiederholungen bleibt rechnerisch ≈
1,5 %. `SeriesProbePreviewTests` kippte in diesem Bau einmal (`Ohne_genug_Vorschaubilder_geht_es_nicht_mit_Grund`, einzeln immer grün); die
Erreichbarkeit der Bibliothek lief bis jetzt über den Thread-Pool (S14) — ob das die Ursache war, ist nicht belegt: nach der Änderung in 10
Läufen der Klassen `SeriesProbePreviewTests`, `HuginFinishTests` und `MergeServiceTests` und in allen vollen Läufen unten grün, nicht wieder
aufgetreten (auch `Geaenderte_Serie_macht_ungueltig_und_entfernte_wird_aufgeraeumt` nicht, der vor 0.5.59 gelegentlich kippte). Der Test
schreibt jetzt den Grund des Scheiterns mit, falls er wieder kippt.

### 5. Selbst-Review (Code-Review, Stufe „medium“)

Zehn Meldungen. **Behoben:** (1) ein gescheiterter weiterer Ausrichtungs-Lauf warf die erste, brauchbare Ausrichtung weg (Nr. 4);
(2) OpenCV-Lesegrenze 2^30 Pixel für Hugin-Ergebnisse vor dem Zuschnitt (S11); (4) dasselbe DNG für JPEG und TIFF desselben Stamms (S6);
(6) gesperrter Rest „.remove“ und (7) gesperrter Rest „.extract“ hielten Entfernen auf (S12); (8) Zähler der selbsttätigen Probe-Anforderung
je Serie (W9); (9) Meldung „nicht geprüft“ während des Ladens und keine nach dem Prüf-Vermerk (S3); (10) Datei-Fehler mit Grund statt nur Typ
(H11). **Zurückgewiesen:** (3) „Weiß nach der Vignettierungs-Korrektur gemessen bleicht ungesättigte Ecken aus“ — gewollt: gemessen wird die
Helligkeit der Szene, nicht der Sensorwert. Ein Himmel, der in der Ecke nach der Korrektur beim 1,8-Fachen der Sättigung liegt, ist in der
Bildmitte gesättigt und wird dort genauso nach Weiß gezogen; vor der Korrektur gemessen hinge der Übergang von der Lage im Bild ab (je Bild
Ellipsen, Nr. 1). (5) „Fenster lässt Fotos mit DNG nur in OneDrive ganz aus, statt das JPEG zu nehmen“ — mit ausdrücklich gewählter Quelle
„RAW“ sagt die Frage „Ohne diese Fotos“, und so bleibt es; aus dem JPEG zu lesen wäre eine stille Mischung. „Automatisch“ wählt in dem Fall
gar nicht erst RAW (S1).

### 6. Prüfläufe vor dem Commit

Nacheinander, Debug-Bau im Worktree (Ausgaben unter `werkzeuge\runs\stufe3-fix\pruef`):

| Lauf | Ergebnis |
|---|---|
| `dotnet build Lumora.slnx -c Debug` | 0 Warnungen, 0 Fehler |
| Unit (`Lumora.Tests`) | 1 824 grün, 4 übersprungen (2 min 13 s) |
| Imaging ohne Hugin | 193 grün, 1 übersprungen (der Test mit echtem Hugin; 2 min 50 s) |
| Imaging mit `LUMORA_HUGIN_DIR` | 194 grün (3 min 5 s) |
| WPF, zweimal | je 1 490 grün, 9 übersprungen (1 min 51 s / 1 min 52 s). Der erste Durchgang fand den Größen-Test aus 0.5.57, der „Voll“ noch ausgegraut erwartete — an die Entscheidung W6 angepasst, danach zweimal grün |
| Integrations-Test mit echtem Hugin einzeln | 15 von 15 (Nr. 4) |
| `SeriesProbePreviewTests` + `HuginFinishTests` + `MergeServiceTests` | 10 von 10 |
| Rauchtest ohne Hugin (frische Kopie der Testbibliothek) | 66 OK, 0 Fehler (322 s) |
| Rauchtest mit `LUMORA_HUGIN_DIR` | 66 OK, 0 Fehler (341 s; Hugin richtete 3/3 Fotos mit 0,1 px aus) |

### 7. Offen

- **Abnahme Stufe 3** bei Herbert offen, dazu die Bildfehler am eigenen Bildschirm (Vorher/Nachher-Bilder unter `werkzeuge\runs\stufe3-fix`).
- **Belichtung im Gegenlicht** bleibt wie in 0.5.58 (Auftrag: Gesamthelligkeit nicht ändern) — ob das Bild insgesamt heller soll, entscheidet
  Herbert; Kugel-15 bleibt deshalb bei ΔE ≈ 13,5 zu Photoshop (Photoshop ist bearbeitet). Kugel-14 ΔE 4,23 → 4,54: Schein und Sonne sind
  jetzt heller als im Photoshop-Bild.
- **Weiß nach dem Tonwert-Abgleich:** der Abgleich auf die Referenz bildet das hellste Weiß auf ≈ 247 statt 255 ab (Sonne L* 97 statt 100).
- **Himmel nahe der Sonne** ist heller als vorher (weicher Schein statt Himmelsfarbe bis an die Scheibe) — gewollt, aber von Herbert
  anzusehen.
- **Hugin-Ergebnis** mit der neuen Entwicklung nicht eigens nachgemessen (gleiche Entwicklung, gleiche Nachbearbeitung).
- **H13 teilweise:** Kacheln und Schwarzwert-Versatz im Testschreiber nicht abgedeckt.
- **LaMa** mit Hugin weiter nur mit dem Ersatz-Füller getestet.
- **`SeriesProbePreviewTests`:** kippte vor 0.5.59 gelegentlich in der ganzen Folge; danach nicht mehr beobachtet, Ursache nicht belegt
  (Verdacht: Last im Thread-Pool, S14). Der Test schreibt den Grund jetzt mit.
