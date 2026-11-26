using Lumora.Domain.Enums;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Series;
using Lumora.Services.Metadata;
using static Lumora.Imaging.Tests.Series.SeriesTestData;

namespace Lumora.Imaging.Tests.Series;

/// <summary>
/// Reine Regeln der Serien-Erkennung (ADR-0078 Punkt 4/6, Abnahme Nr. 18): Stufe A (enge Läufe, Intervalle, DJI-Ordner, RAW-Geschwister,
/// breite Dateien), Arten und Sicherheit, Aufnahmeart aus dem Gimbal bzw. nach Bildzahl, Abgleich mit dem Benutzerzustand.
/// </summary>
public sealed class SeriesRulesTests
{
    private static readonly SeriesSettings Settings = SeriesSettings.Default;

    // ------------------------------------------------------------------ Stufe A

    [Fact]
    public void Enger_Lauf_endet_an_einer_grossen_Luecke_und_braucht_mindestens_drei_Fotos()
    {
        // 4 Fotos im 2-s-Takt, 40 s Pause, 2 Fotos, 40 s Pause, 3 Fotos
        var photos = HandPhotos([0, 2, 4, 6, 46, 48, 88, 89, 90]);

        var runs = SeriesDetector.FindRuns("Urlaub", photos, Settings).Runs;

        runs.Should().HaveCount(2);
        runs[0].Kind.Should().Be(SeriesRunKind.Tight);
        runs[0].Photos.Select(p => p.FileId).Should().Equal(100, 101, 102, 103);
        runs[1].Photos.Select(p => p.FileId).Should().Equal(106, 107, 108);
    }

    [Fact]
    public void Enger_Lauf_folgt_dem_Median_der_Luecken_bis_zum_Panorama_Abstand_und_hoechstens_zehn_Minuten()
    {
        // Lücken 5 s: erste Lücke über 3 s → kein Lauf; Lücken 2 s mit einem Ausreißer 4 s (≤ 2,5 × Median) → ein Lauf
        SeriesDetector.FindRuns(null, HandPhotos(Every(5, 6)), Settings).Runs.Should().BeEmpty();
        SeriesDetector.FindRuns(null, HandPhotos([0, 2, 4, 6, 10, 12]), Settings).Runs.Should().ContainSingle().Which.Photos.Should().HaveCount(6);

        // unregelmäßige Lücken 1,5–4,5 s über ≈ 13 min (kein Intervall: die Zeiten laufen der Geraden davon) → bricht nach 10 min
        var random = new Random(42);
        var offsets = new List<double> { 0 };
        for (var i = 1; i < 260; i++)
        {
            offsets.Add(offsets[^1] + 1.5 + (3 * random.NextDouble()));
        }

        var long1 = SeriesDetector.FindRuns(null, HandPhotos(offsets), Settings).Runs;
        long1.Should().NotContain(r => r.Kind == SeriesRunKind.Interval, "eine Handserie mit wechselnden Lücken ist kein Zeitraffer");
        long1.Should().HaveCountGreaterThan(1).And.OnlyContain(r => r.Duration <= TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void Ohne_Kamera_im_EXIF_gibt_es_keine_Zeitlaeufe()
        => SeriesDetector.FindRuns("Downloads", HandPhotos(Every(0, 30)).Select(p => p with { Camera = null }).ToList(), Settings).Runs
            .Should().BeEmpty("Bildschirmfotos und Messenger-Bilder mit derselben Sekunde sind kein Serienbild");

    [Fact]
    public void Intervall_braucht_zwanzig_gleichmaessige_Fotos()
    {
        var photos = HandPhotos(Every(5, 25));

        var runs = SeriesDetector.FindRuns(null, photos, Settings).Runs;

        runs.Should().ContainSingle().Which.Kind.Should().Be(SeriesRunKind.Interval);
        SeriesDetector.FindRuns(null, HandPhotos(Every(5, 19)), Settings).Runs.Should().BeEmpty("19 Fotos sind zu wenig, Lücken von 5 s kein enger Lauf");
    }

    [Theory]
    [InlineData("100_0001", Drone, true)]
    [InlineData("101_0042", "DJI FC3170", true)]
    [InlineData("100_0001", null, true)]
    [InlineData("100_0001", "Canon EOS 80D", false)]
    [InlineData("Panorama", Drone, false)]
    [InlineData("100MEDIA", "DJI FC3170", false)]
    public void DJI_Ordner_erkennt_Name_und_Drohnen_Kamera(string folder, string? camera, bool expected)
    {
        var photos = DjiPhotos(9, gimbal: false).Select(p => p with { Camera = camera, CapturedAt = p.CapturedAt!.Value.AddMinutes(p.FileId * 7) }).ToList(); // ohne Zeit-Nähe

        var runs = SeriesDetector.FindRuns(folder, photos, Settings).Runs;

        (runs.Count == 1 && runs[0].Kind == SeriesRunKind.DjiFolder).Should().Be(expected);
    }

    [Fact]
    public void DJI_Ordner_teils_nur_in_OneDrive_bleibt_ein_Lauf_ohne_sicheren_Vorschlag()
    {
        // Nachtrag 0.5.54: Kugel-Ordner mit 26 Fotos, 20 lokal (Drohnen-Kamera, Gimbal gelesen) und 6 Platzhalter (noch ohne Kamera und
        // Zeit) — zerfiel in „Zylinder 0,95, angeboten, ohne OneDrive-Hinweis“ (20) und „Automatisch“ (6)
        var all = DjiPhotos(26, gimbal: true);
        var photos = all.Take(20).Concat(all.Skip(20).Select(p => p with { Camera = null, CapturedAt = null, Details = null, Access = SeriesPhotoAccess.OnlineOnly })).ToList();

        var runs = SeriesDetector.FindRuns("100_0001", photos, Settings).Runs;

        var run = runs.Should().ContainSingle("ein Ordner, ein Panorama").Subject;
        run.Kind.Should().Be(SeriesRunKind.DjiFolder);
        run.Photos.Should().HaveCount(26);
        var series = SeriesClassifier.Classify(run, null, Settings)!;
        series.Projection.Should().Be(PanoramaProjection.Auto, "Gimbal nur für 20 von 26 (< 80 %) — keine Aufnahmeart aus einem Teil");
        series.Reasons.Should().Contain(["online-only:6", SeriesReasons.NoSuggestion]);
        series.Confidence.Should().BeLessThan(SeriesLimits.OfferThreshold, "kein Ein-Klick, kein Stapel");
        series.Items.Should().HaveCount(26);

        // Gimbal für ≥ 80 % des Laufs (21 von 26): Aufnahmeart aus dem Gimbal, der Hinweis bleibt
        var mostly = all.Take(21).Concat(all.Skip(21).Select(p => p with { Camera = null, Details = null, Access = SeriesPhotoAccess.OnlineOnly })).ToList();
        var known = SeriesClassifier.Classify(SeriesDetector.FindRuns("100_0001", mostly, Settings).Runs.Single(), null, Settings)!;
        known.Reasons.Should().Contain([SeriesReasons.Gimbal, "online-only:5"]);
        known.Projection.Should().NotBe(PanoramaProjection.Auto);

        // eine andere Kamera im DJI-Ordner bleibt draußen und läuft über die normale Erkennung
        var phone = HandPhotos([0, 1, 2], firstId: 500).Select(p => p with { CapturedAt = p.CapturedAt!.Value.AddHours(1) }).ToList();
        var mixed = SeriesDetector.FindRuns("100_0001", [.. photos, .. phone], Settings).Runs;
        mixed.Should().HaveCount(2);
        mixed.Single(r => r.Kind == SeriesRunKind.DjiFolder).Photos.Should().HaveCount(26);
        mixed.Single(r => r.Kind == SeriesRunKind.Tight).Photos.Select(p => p.FileId).Should().Equal(500, 501, 502);
    }

    [Fact]
    public void RAW_mit_JPEG_Geschwister_zaehlt_einmal_und_breite_Dateien_sind_keine_Quelle()
    {
        var jpgs = HandPhotos([0, 1, 2, 3], width: 4000, height: 3000);
        var raws = jpgs.Select(p => p with { FileId = p.FileId + 50, Name = Path.ChangeExtension(p.Name, ".dng"), Extension = ".dng", Width = 960, Height = 640 }).ToList();
        var wide = jpgs[0] with { FileId = 999, Name = "IMG_0000_pano.jpg", Width = 16000, Height = 3000, CapturedAt = T0 };

        var stage = SeriesDetector.FindRuns(null, [.. jpgs, .. raws, wide], Settings);

        stage.Runs.Should().ContainSingle().Which.Photos.Select(p => p.FileId).Should().Equal(100, 101, 102, 103);
        stage.Wide.Select(p => p.FileId).Should().Equal(999);
    }

    // ------------------------------------------------------------------ DJI: Aufnahmeart

    [Theory]
    [InlineData(26, PanoramaProjection.Spherical360, "gimbal-rows:8-8-8-2")]
    [InlineData(21, PanoramaProjection.Cylindrical, "gimbal-rows:7-7-7")]
    [InlineData(9, PanoramaProjection.Perspective, "gimbal-rows:3-3-3")]
    [InlineData(3, PanoramaProjection.Vertical, "gimbal-rows:1-1-1")]
    public void DJI_Ordner_mit_Gimbal_ergibt_die_Aufnahmeart_aus_Gier_und_Neigung(int count, PanoramaProjection expected, string rows)
    {
        var run = new SeriesRun(SeriesRunKind.DjiFolder, DjiPhotos(count, gimbal: true));

        var series = SeriesClassifier.Classify(run, null, Settings)!;

        series.Kind.Should().Be(SeriesKind.Panorama);
        series.Method.Should().Be(MergeMethod.Panorama);
        series.Projection.Should().Be(expected);
        series.Confidence.Should().Be(0.95);
        series.Reasons.Should().Contain([SeriesReasons.DjiFolder, SeriesReasons.Gimbal, rows]);
        series.Items.Should().HaveCount(count).And.OnlyContain(i => i.Role != null && i.Role.StartsWith("row:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(26, PanoramaProjection.Spherical360, 0.8)]
    [InlineData(21, PanoramaProjection.Cylindrical, 0.8)]
    [InlineData(9, PanoramaProjection.Perspective, 0.8)]
    [InlineData(3, PanoramaProjection.Vertical, 0.8)]
    [InlineData(14, PanoramaProjection.Auto, 0.6)]
    public void DJI_Ordner_ohne_Gimbal_nach_Bildzahl_und_sonst_Automatisch_ohne_Ein_Klick(int count, PanoramaProjection expected, double confidence)
    {
        var run = new SeriesRun(SeriesRunKind.DjiFolder, DjiPhotos(count, gimbal: false));

        var series = SeriesClassifier.Classify(run, null, Settings)!;

        series.Projection.Should().Be(expected);
        series.Confidence.Should().Be(confidence);
        if (expected == PanoramaProjection.Auto)
        {
            series.Reasons.Should().Contain(SeriesReasons.NoSuggestion);
            series.Confidence.Should().BeLessThan(SeriesLimits.OfferThreshold, "kein Ein-Klick-Vorschlag (Abnahme Nr. 18)");
        }
    }

    [Fact]
    public void DJI_Ordner_ausserhalb_der_Muster_nimmt_die_Aufnahmeart_aus_den_Gimbal_Winkeln()
    {
        // 14 Fotos: volle Drehung in zwei Reihen ohne Nadir → Kugel; 10 Fotos über 150° → Zylinder
        var full = Enumerable.Range(0, 14).Select(i => new DjiGimbal(i % 7 * 52.0, i < 7 ? 0 : -30, 0, null)).ToList();
        var half = Enumerable.Range(0, 10).Select(i => new DjiGimbal(i * 16.0, -10, 0, null)).ToList();

        Classify(full).Projection.Should().Be(PanoramaProjection.Spherical360);
        Classify(half).Projection.Should().Be(PanoramaProjection.Cylindrical);

        static DetectedSeries Classify(List<DjiGimbal> gimbals)
            => SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.DjiFolder, gimbals.Select((g, i) => new SeriesPhoto(i + 1, $"D{i}.jpg", ".jpg", T0.AddSeconds(i * 2), Drone, 4000, 3000,
                SeriesPhotoAccess.Local, CaptureDetails.Empty.WithGimbal(g))).ToList()), null, SeriesSettings.Default)!;
    }

    [Fact]
    public void Platzhalter_zaehlen_mit_Katalogdaten_mit_Grund_und_weniger_Sicherheit()
    {
        var run = new SeriesRun(SeriesRunKind.DjiFolder, DjiPhotos(26, gimbal: false, access: SeriesPhotoAccess.OnlineOnly));

        var series = SeriesClassifier.Classify(run, null, Settings)!;

        series.Projection.Should().Be(PanoramaProjection.Spherical360, "nach Bildzahl, ohne die Dateien zu öffnen");
        series.Confidence.Should().Be(0.7);
        series.Reasons.Should().Contain("online-only:26");
    }

    [Fact]
    public void Kopien_derselben_Aufnahme_zaehlen_einmal_und_Panorama_Belichtungsreihe_erkennt_den_Zyklus()
    {
        var photos = DjiPhotos(21, gimbal: true);
        var copies = photos.Select(p => p with { FileId = p.FileId + 100, Name = "copy-" + p.Name }).ToList();
        var series = SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.DjiFolder, [.. photos, .. copies]), null, Settings)!;
        series.Items.Should().HaveCount(21);
        series.Reasons.Should().Contain("copies:21");

        // 9 Stellungen × 3 Belichtungen (gleiche Stellung, verschiedene Zeiten)
        var bracketed = DjiPattern(9).SelectMany((g, k) => Enumerable.Range(0, 3).Select(e => (g, k, e)))
            .Select((x, i) => new SeriesPhoto(i + 1, $"B{i}.jpg", ".jpg", T0.AddSeconds(i), Drone, 4000, 3000, SeriesPhotoAccess.Local,
                CaptureDetails.Empty.WithGimbal(x.g) with { ExposureTime = 1 / 500.0 * Math.Pow(4, x.e) })).ToList();
        var hdr = SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.DjiFolder, bracketed), null, Settings)!;
        hdr.Kind.Should().Be(SeriesKind.PanoramaBracket);
        hdr.Method.Should().Be(MergeMethod.HdrPanorama);
        hdr.Projection.Should().Be(PanoramaProjection.Perspective);
        hdr.Reasons.Should().Contain("brackets:9x3");
    }

    // ------------------------------------------------------------------ Aus der Hand

    private static List<OverlapMeasurement?> Pairs(int count, double overlap, double dx, double dy = 0, double scale = 1)
        => Enumerable.Range(0, count).Select(_ => (OverlapMeasurement?)new OverlapMeasurement { Matched = true, Inliers = 80, Overlap = overlap, Dx = dx, Dy = dy, Scale = scale, WidthA = 480, HeightA = 360 }).ToList();

    [Fact]
    public void Handserie_mit_Schwenk_und_Ueberlappung_ist_ein_Panorama_mit_Aufnahmeart_aus_Brennweite_und_Schwenk()
    {
        var details = CaptureDetails.Empty with { FocalLength35 = 26, ExposureTime = 1 / 500.0, FNumber = 1.8, Iso = 50 };
        var photos = HandPhotos(Every(1.5, 12), details: details);

        var series = SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.Tight, photos), Pairs(11, 0.6, 0.4), Settings)!;

        series.Kind.Should().Be(SeriesKind.Panorama);
        series.Projection.Should().Be(PanoramaProjection.Spherical360, "11 Schritte zu 40 % bei ≈ 69° Bildbreite ≈ 370°");
        series.Confidence.Should().BeInRange(0.6, 0.8);
        series.Reasons.Should().Contain(["overlap:60", "motion:pan"]);

        var short1 = SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.Tight, photos.Take(4).ToList()), Pairs(3, 0.6, 0.4), Settings)!;
        short1.Projection.Should().Be(PanoramaProjection.Cylindrical, "3 Schritte ≈ 152°");
        var noCamera = SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.Tight, photos.Take(4).Select(p => p with { Camera = null }).ToList()), Pairs(3, 0.6, 0.4), Settings)!;
        noCamera.Projection.Should().Be(PanoramaProjection.ShiftOnly, "ohne Kamera im EXIF (Scans)");
    }

    [Fact]
    public void Stehende_Kamera_mit_kurzen_Luecken_ist_ein_Serienbild_mit_Vorschlag_nach_ISO_Gesichtern_und_Dauer()
    {
        var bright = CaptureDetails.Empty with { ExposureTime = 1 / 250.0, FNumber = 2, Iso = 100, SubSecMs = 0 };
        var photos = HandPhotos(Every(0.5, 6), details: bright);

        var burst = SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.Tight, photos), Pairs(5, 0.97, 0.01), Settings)!;
        burst.Kind.Should().Be(SeriesKind.Burst);
        burst.Confidence.Should().Be(0.8);
        burst.Method.Should().Be(MergeMethod.Denoise);

        var dark = photos.Select(p => p with { Details = bright with { Iso = 3200 } }).ToList();
        SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.Tight, dark), Pairs(5, 0.97, 0.01), Settings)!.Reasons.Should().Contain("iso:3200");
        var group = photos.Select(p => p with { Faces = 3 }).ToList();
        SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.Tight, group), Pairs(5, 0.97, 0.01), Settings)!.Method.Should().Be(MergeMethod.GroupShot);

        // ohne Bildprüfung: nur unter der Marken-Schwelle
        var unchecked1 = SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.Tight, photos), null, Settings)!;
        unchecked1.Confidence.Should().Be(0.6);
        unchecked1.Reasons.Should().Contain(SeriesReasons.NoImageCheck);
    }

    [Fact]
    public void Zoom_ohne_Ueberlappung_und_lange_Luecken_ohne_Bildpruefung_ergeben_keine_Serie()
    {
        var photos = HandPhotos(Every(1, 5));
        SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.Tight, photos), Pairs(4, 0.8, 0.02, scale: 1.3), Settings).Should().BeNull("Zoomfahrt");
        var none = Enumerable.Range(0, 4).Select(_ => (OverlapMeasurement?)new OverlapMeasurement { Matched = false }).ToList();
        SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.Tight, photos), none, Settings).Should().BeNull("geprüft, überlappt nicht");
        SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.Tight, HandPhotos(Every(3.5, 5))), null, Settings).Should().BeNull("Lücken über 2 s ohne Bildprüfung");
    }

    [Fact]
    public void Belichtungsreihe_aus_ExposureMode_2_oder_aus_Stufen_von_mindestens_0_7_EV()
    {
        var auto = HandPhotos([0, 0.3, 0.6], details: CaptureDetails.Empty with { ExposureMode = 2, SubSecMs = 0, FocalLength35 = 24 });
        var a = SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.Tight, auto), null, Settings)!;
        a.Kind.Should().Be(SeriesKind.ExposureBracket);
        a.Method.Should().Be(MergeMethod.ExposureFusion);
        a.Confidence.Should().Be(0.9);

        var stepped = new[] { 1 / 1000.0, 1 / 250.0, 1 / 60.0 }
            .Select((t, i) => new SeriesPhoto(200 + i, $"H{i}.jpg", ".jpg", T0.AddSeconds(i * 0.4), "Cam", 6000, 4000, SeriesPhotoAccess.Local,
                CaptureDetails.Empty with { ExposureTime = t, FNumber = 8, Iso = 100, FocalLength35 = 24, SubSecMs = 0 })).ToList();
        var s = SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.Tight, stepped), null, Settings)!;
        s.Kind.Should().Be(SeriesKind.ExposureBracket);
        s.Reasons.Should().Contain(["ev-steps:3", "ev-range:4.1"]);
        s.Items.Select(i => i.Role).Should().Equal("ev:-2.0", "ev:0.0", "ev:+2.1");

        SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.Tight, stepped), null, Settings with { Kinds = new HashSet<SeriesKind> { SeriesKind.Panorama } })
            .Should().BeNull("Art abgeschaltet");
    }

    // ------------------------------------------------------------------ Abgleich

    private static DetectedSeries Detected(params int[] ids)
        => new(SeriesKind.Panorama, MergeMethod.Panorama, PanoramaProjection.Cylindrical, 0.95, ["dji-folder"],
            ids.Select((id, n) => new DetectedSeriesItem(id, T0.AddSeconds(n))).ToList(), Drone);

    [Fact]
    public void Abgleich_behaelt_Id_Zustand_und_Handarbeit_ab_der_Haelfte_gemeinsamer_Fotos()
    {
        var stored = new StoredSeries(7, SeriesState.Dismissed,
            [new(1, SeriesItemOrigin.Detected, 0, null), new(2, SeriesItemOrigin.Detected, 1, null), new(3, SeriesItemOrigin.Excluded, 2, null), new(9, SeriesItemOrigin.Added, 3, null)], "s", SeriesKind.Panorama);
        var folder = new HashSet<int> { 1, 2, 3, 4, 9 };

        var plan = SeriesReconciler.Plan([stored], [Detected(1, 2, 3, 4)], folder);

        plan.Delete.Should().BeEmpty();
        var kept = plan.Keep.Should().ContainSingle().Subject;
        kept.ExistingId.Should().Be(7);
        kept.State.Should().Be(SeriesState.Dismissed, "„Keine Serie“ bleibt über jede Erkennung");
        kept.Items.Select(i => (i.FileId, i.Origin)).Should().BeEquivalentTo([(1, SeriesItemOrigin.Detected), (2, SeriesItemOrigin.Detected),
            (3, SeriesItemOrigin.Excluded), (4, SeriesItemOrigin.Detected), (9, SeriesItemOrigin.Added)]);
    }

    [Fact]
    public void Abgleich_loescht_nicht_mehr_erkannte_ohne_Benutzerzustand_und_legt_neue_an()
    {
        var old = new StoredSeries(5, SeriesState.Seen, [new(1, SeriesItemOrigin.Detected, 0, null), new(2, SeriesItemOrigin.Detected, 1, null), new(3, SeriesItemOrigin.Detected, 2, null)], "s", SeriesKind.Burst);
        var dismissed = new StoredSeries(6, SeriesState.Dismissed, [new(20, SeriesItemOrigin.Detected, 0, null), new(21, SeriesItemOrigin.Detected, 1, null), new(99, SeriesItemOrigin.Detected, 2, null)], "s", SeriesKind.Burst);
        var folder = new HashSet<int> { 1, 2, 3, 10, 11, 12, 20, 21 }; // 99 hat den Ordner verlassen

        var plan = SeriesReconciler.Plan([old, dismissed], [Detected(10, 11, 12), Detected(11, 12)], folder);

        plan.Delete.Should().Equal(5);
        plan.Keep.Should().HaveCount(2, "die zweite erkannte Serie hat keine eigenen Fotos mehr — ein Foto gehört höchstens einer");
        plan.Keep.Should().Contain(p => p.ExistingId == null && p.Items.Select(i => i.FileId).SequenceEqual(new[] { 10, 11, 12 }));
        var kept = plan.Keep.Single(p => p.ExistingId == 6);
        kept.Items.Select(i => i.FileId).Should().Equal([20, 21], "nicht mehr erkannt, aber verworfen: bleibt — ohne das Foto, das den Ordner verlassen hat");
    }

    [Fact]
    public void Abgleich_ein_Foto_gehoert_einer_Serie_und_Ausnahmen_sowie_fehlende_Fotos_behalten_ihre_Handarbeit()
    {
        // verworfene Serie {1..10} mit einer Ausnahme; neu erkannt {7..30} (4 gemeinsame < 50 % von 10) → keine Übereinstimmung
        var dismissed = new StoredSeries(3, SeriesState.Dismissed, [.. Enumerable.Range(1, 10).Select(i => new StoredSeriesItem(i, i == 2 ? SeriesItemOrigin.Excluded : SeriesItemOrigin.Detected, i, null))], "s", SeriesKind.Panorama);
        var seen = new StoredSeries(4, SeriesState.Seen, [new(40, SeriesItemOrigin.Detected, 0, null), new(41, SeriesItemOrigin.Excluded, 1, null)], "s", SeriesKind.Burst);
        var folder = Enumerable.Range(1, 45).ToHashSet(); // 41 ist „fehlt“, liegt aber noch mit Katalogzeile im Ordner

        var plan = SeriesReconciler.Plan([dismissed, seen], [Detected([.. Enumerable.Range(7, 24)])], folder);

        plan.Keep.Single(p => p.ExistingId == 3).Items.Select(i => i.FileId).Should().Equal([1, 2, 3, 4, 5, 6], "die Fotos 7–10 gehören jetzt nur der erkannten Serie");
        plan.Keep.Single(p => p.ExistingId == 4).Items.Should().Contain(i => i.FileId == 41 && i.Origin == SeriesItemOrigin.Excluded,
            "herausgenommen ist Benutzerzustand — die Serie bleibt, auch wenn sie gerade nicht erkannt wird");
        plan.Delete.Should().BeEmpty();
    }

    [Fact]
    public void Abgleich_hinzugefuegt_geht_vor_erkannt()
    {
        // Nachtrag 0.5.54: Foto 1 von Serie A zu Serie B hinzugefügt — die nächste Erkennung findet es wieder in A; es bleibt in B
        var a = new StoredSeries(1, SeriesState.Seen, [new(1, SeriesItemOrigin.Excluded, 0, null), new(2, SeriesItemOrigin.Detected, 1, null), new(3, SeriesItemOrigin.Detected, 2, null)], "s", SeriesKind.Burst);
        var b = new StoredSeries(2, SeriesState.New, [new(4, SeriesItemOrigin.Detected, 0, null), new(5, SeriesItemOrigin.Detected, 1, null), new(6, SeriesItemOrigin.Detected, 2, null), new(1, SeriesItemOrigin.Added, 3, null)], "s", SeriesKind.Burst);
        var folder = Enumerable.Range(1, 6).ToHashSet();

        var plan = SeriesReconciler.Plan([a, b], [Detected(1, 2, 3), Detected(4, 5, 6)], folder);

        plan.Keep.Single(p => p.ExistingId == 2).Items.Should().Contain(i => i.FileId == 1 && i.Origin == SeriesItemOrigin.Added);
        plan.Keep.Single(p => p.ExistingId == 1).Items.Where(i => i.Origin != SeriesItemOrigin.Excluded).Select(i => i.FileId).Should().Equal([2, 3]);

        // auch ohne die Ausnahme in A (Altbestand): das hinzugefügte Foto gehört B, nicht der größeren erkannten Serie
        var legacy = a with { Items = [new(1, SeriesItemOrigin.Detected, 0, null), new(2, SeriesItemOrigin.Detected, 1, null), new(3, SeriesItemOrigin.Detected, 2, null)] };
        var again = SeriesReconciler.Plan([legacy, b], [Detected(1, 2, 3, 7), Detected(4, 5, 6)], new HashSet<int>([.. folder, 7]));
        again.Keep.Single(p => p.ExistingId == 1).Items.Select(i => i.FileId).Should().Equal([2, 3, 7]);
        again.Keep.Single(p => p.ExistingId == 2).Items.Select(i => i.FileId).Should().Contain(1);
    }

    [Fact]
    public void Vorhandenes_Ergebnis_breit_oder_mehr_Pixel_aber_kein_Sensor_Format()
    {
        var sources = HandPhotos(Every(1, 5), width: 4032, height: 2268);
        var wide = sources[0] with { FileId = 900, Width = 16000, Height = 3000 };
        var crop = sources[0] with { FileId = 901, Width = 5254, Height = 2726 }; // zugeschnittenes Panorama aus wenigen Fotos
        var highRes = sources[0] with { FileId = 902, Width = 8160, Height = 6120 }; // 50-MP-Aufnahme der Kamera

        SeriesIndexService.IsWideResult(wide, sources).Should().BeTrue();
        SeriesIndexService.IsWideResult(crop, sources, () => 0).Should().BeTrue("mehr als 1,5 × die Pixel, eigene Maße");
        SeriesIndexService.IsWideResult(highRes, sources, () => 12).Should().BeFalse("ein Sensor-Format der Kamera ist kein zusammengefügtes Ergebnis");
        SeriesIndexService.IsWideResult(sources[1] with { FileId = 903 }, sources, () => 0).Should().BeFalse();
    }

    [Fact]
    public void Unlesbare_Vorschaubilder_zaehlen_als_nicht_geprueft()
    {
        var details = CaptureDetails.Empty with { ExposureTime = 1 / 250.0, FNumber = 2, Iso = 100, SubSecMs = 0 };
        var photos = HandPhotos(Every(0.5, 4), details: details);
        var unreadable = Enumerable.Range(0, 3).Select(_ => (OverlapMeasurement?)new OverlapMeasurement { Unreadable = true }).ToList();

        var series = SeriesClassifier.Classify(new SeriesRun(SeriesRunKind.Tight, photos), unreadable, Settings)!;

        series.Kind.Should().Be(SeriesKind.Burst);
        series.Reasons.Should().Contain(SeriesReasons.NoImageCheck, "wie ohne Hilfsprozess — nicht „geprüft, überlappt nicht“");
    }
    [Fact]
    public void Ordner_Stand_traegt_nur_online_und_lokal_Nachzuholendes_als_Anhang()
    {
        const string signature = "26:30:1749888000:26:45496.5:26|v1|k*b2p15m3";
        var stored = SeriesFolderState.Compose(signature, notLocal: 6, incomplete: 2);
        stored.Should().Be(signature + "|o6|r2");
        var state = new SeriesFolderState(1, 1, @"C:\x\100_0001", 26, signature, stored);
        (state.StoredBase, state.StoredNotLocal, state.StoredIncomplete).Should().Be((signature, 6, 2));
        var plain = state with { Stored = SeriesFolderState.Compose(signature, 0, 0) };
        (plain.StoredBase, plain.StoredNotLocal, plain.StoredIncomplete).Should().Be((signature, 0, 0));
        (state with { Stored = signature + "|o9" }).StoredNotLocal.Should().Be(9, "Stand aus 0.5.52/0.5.53 bleibt lesbar");
    }

    [Fact]
    public void Signatur_haengt_nur_an_den_Fotos()
        => SeriesReconciler.Signature([3, 1, 2]).Should().Be(SeriesReconciler.Signature([1, 2, 3])).And.NotBe(SeriesReconciler.Signature([1, 2, 4])).And.HaveLength(12);

    // ------------------------------------------------------------------ Vorschlag der Aufnahmeart

    [Fact]
    public void Kreisbogen_und_Reihen_der_Neigung()
    {
        PanoramaLayoutGuesser.CircularSpan([170, -170, 175]).Should().BeApproximately(20, 1e-9, "über ±180° hinweg");
        PanoramaLayoutGuesser.CircularSpan(Enumerable.Range(0, 8).Select(i => i * 45.0)).Should().Be(315);
        PanoramaLayoutGuesser.Rows([13, 13, -17, -17, -47, -75]).Should().Equal(2, 2, 1, 1);
        PanoramaLayoutGuesser.ByDjiCount(26).Should().Be(PanoramaProjection.Spherical360);
        PanoramaLayoutGuesser.ByDjiCount(4).Should().Be(PanoramaProjection.Auto);
    }
}
