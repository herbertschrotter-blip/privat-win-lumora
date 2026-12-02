using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.Messaging;
using Lumora.Services.ModelPackages;

namespace Lumora.Tests.ModelPackages;

/// <summary>
/// Hugin in Modelle &amp; Daten (ADR-0078 Stufe 3 Teil C, ADR-0070 Nachtrag 0.5.58) ohne echtes Paket und ohne Netz: ein Ersatz-Paket mit
/// bekannter Prüfsumme, ein Ersatz für das Verwaltungs-Entpacken (legt die Werkzeuge an), ein Ersatz-Download. Laden nur nach Bestätigung,
/// Prüfsumme, Entpacken in einen Nebenordner und erst nach der Werkzeug-Prüfung an den Platz, „unvollständig“ ohne Werkzeuge und erneutes
/// Entpacken ohne neuen Download, Webseite statt Datei, Entfernen räumt alles weg, Weiterleitungen werden verfolgt.
/// </summary>
public sealed class HuginPackageTests : IDisposable
{
    private static readonly byte[] PackageBytes = Encoding.ASCII.GetBytes("Ersatz-Installationspaket für Tests " + new string('x', 4000));

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lumora-hugin-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static ModelPackageDefinition TestDefinition() => HuginPackage.Definition with
    {
        DownloadSize = PackageBytes.Length,
        Files = [new ModelPackageFile(HuginPackage.MsiName, PackageBytes.Length, Convert.ToHexStringLower(SHA256.HashData(PackageBytes)))],
    };

    private HuginPackageSource Source(FakeDownloader downloader, FakeExtractor extractor, string? overrideDir = null)
        => new(new ModelStorage(Path.Combine(_root, "models")), downloader, extractor, overrideDirectory: overrideDir, definition: overrideDir is null ? TestDefinition() : null);

    [Fact]
    public void Paket_nennt_Quelle_Groesse_Pruefsumme_und_Lizenz_und_gehoert_zu_den_Programmen()
    {
        var d = HuginPackage.Definition;
        d.Group.Should().Be(ModelPackageGroup.Program);
        d.Version.Should().Be("2026.0.0");
        d.DownloadSize.Should().Be(50_270_208);
        d.FileList.Should().ContainSingle(f => f.RelativePath == "Hugin-2026.0.0-win64.msi" && f.Size == 50_270_208
                                                && f.Sha256 == "045e304ad231cd6db6836f4395940ca65ab67f0d5d9d6bbee936ff0782a611f6");
        d.License.Should().Contain("GPL");
        HuginPackage.DownloadUri.Host.Should().Be("sourceforge.net");
        HuginPackage.DownloadUri.Scheme.Should().Be(Uri.UriSchemeHttps);
        HuginPackage.RequiredTools.Should().Contain(["cpfind", "autooptimiser", "nona", "enblend", "pano_modify"]);
    }

    [Fact]
    public async Task Laden_nur_nach_Bestaetigung_dann_Pruefsumme_Entpacken_und_Werkzeuge()
    {
        var downloader = new FakeDownloader(PackageBytes);
        var extractor = new FakeExtractor();
        var source = Source(downloader, extractor);
        var manager = new ModelPackageManager([source], new NoMetadata());

        (await manager.GetStatusAsync(HuginPackage.Id)).State.Should().Be(ModelPackageState.NotInstalled);
        var request = manager.DescribeDownload(HuginPackage.Id);
        request.DownloadUri.Should().Be(HuginPackage.DownloadUri);
        var unconfirmed = () => manager.InstallAsync(request);
        await unconfirmed.Should().ThrowAsync<ModelDownloadNotConfirmedException>();
        downloader.Requests.Should().BeEmpty("ohne Bestätigung wird nichts geladen");

        var status = await manager.InstallAsync(request.Confirm());

        status.State.Should().Be(ModelPackageState.Installed);
        downloader.Requests.Should().ContainSingle().Which.Should().Be(HuginPackage.DownloadUri);
        extractor.Calls.Should().ContainSingle().Which.Target.Should().EndWith(HuginPackage.ExtractFolder + ".extract", "erst in einen Nebenordner entpacken");
        source.ToolDirectory.Should().Be(Path.Combine(source.Folder, HuginPackage.ExtractFolder, "Hugin", "bin"));
        Directory.Exists(Path.Combine(source.Folder, HuginPackage.ExtractFolder + ".extract")).Should().BeFalse();
        File.Exists(source.ManifestPath).Should().BeTrue("Prüf-Vermerk nach dem Laden");
        source.RuntimeDirectory.Should().NotBeNull("Laufzeit-Bibliotheken des Pakets für den Suchpfad");
        (await manager.VerifyAsync(HuginPackage.Id)).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task Fehlen_Werkzeuge_ist_das_Paket_unvollstaendig_und_Neu_laden_entpackt_ohne_neuen_Download()
    {
        var downloader = new FakeDownloader(PackageBytes);
        var extractor = new FakeExtractor();
        var source = Source(downloader, extractor);
        var manager = new ModelPackageManager([source], new NoMetadata());
        await manager.InstallAsync(manager.DescribeDownload(HuginPackage.Id).Confirm());

        File.Delete(Path.Combine(source.ToolDirectory!, "nona.exe"));

        var broken = await manager.GetStatusAsync(HuginPackage.Id);
        broken.State.Should().Be(ModelPackageState.Broken);
        broken.Detail.Should().Contain("nona");
        source.ToolDirectory.Should().BeNull();
        (await manager.VerifyAsync(HuginPackage.Id)).Ok.Should().BeFalse();

        await manager.InstallAsync(manager.DescribeDownload(HuginPackage.Id).Confirm());
        downloader.Requests.Should().HaveCount(1, "das Paket liegt schon da und wird nur geprüft und neu entpackt");
        extractor.Calls.Should().HaveCount(2);
        (await manager.GetStatusAsync(HuginPackage.Id)).State.Should().Be(ModelPackageState.Installed);
    }

    [Fact]
    public async Task Ohne_Werkzeuge_im_Paket_bleibt_nichts_liegen()
    {
        var source = Source(new FakeDownloader(PackageBytes), new FakeExtractor { Tools = ["cpfind", "nona"] });
        var manager = new ModelPackageManager([source], new NoMetadata());

        var act = () => manager.InstallAsync(manager.DescribeDownload(HuginPackage.Id).Confirm());

        (await act.Should().ThrowAsync<ModelPackageException>()).Which.Message.Should().Contain("enblend");
        Directory.Exists(Path.Combine(source.Folder, HuginPackage.ExtractFolder)).Should().BeFalse();
        Directory.Exists(Path.Combine(source.Folder, HuginPackage.ExtractFolder + ".extract")).Should().BeFalse();
        source.ToolDirectory.Should().BeNull();
    }

    [Fact]
    public async Task Eine_Webseite_statt_des_Pakets_wird_erkannt_und_verworfen()
    {
        var page = Encoding.ASCII.GetBytes("<!DOCTYPE html><html><body>Ihr Download beginnt gleich …</body></html>");
        var source = Source(new FakeDownloader(page), new FakeExtractor());
        var manager = new ModelPackageManager([source], new NoMetadata());

        var act = () => manager.InstallAsync(manager.DescribeDownload(HuginPackage.Id).Confirm());

        (await act.Should().ThrowAsync<ModelPackageException>()).Which.Message.Should().Contain("Webseite");
        Directory.EnumerateFiles(source.Folder, "*", SearchOption.AllDirectories).Should().BeEmpty("keine halbe Datei bleibt liegen");
    }

    [Fact]
    public async Task Falsche_Pruefsumme_verwirft_das_Paket_ohne_zu_entpacken()
    {
        var wrong = (byte[])PackageBytes.Clone();
        wrong[10] ^= 0x55;
        var extractor = new FakeExtractor();
        var source = Source(new FakeDownloader(wrong), extractor);
        var manager = new ModelPackageManager([source], new NoMetadata());

        var act = () => manager.InstallAsync(manager.DescribeDownload(HuginPackage.Id).Confirm());

        (await act.Should().ThrowAsync<ModelPackageException>()).Which.Message.Should().Contain("Prüfsumme");
        extractor.Calls.Should().BeEmpty();
        File.Exists(Path.Combine(source.Folder, HuginPackage.MsiName)).Should().BeFalse();
    }

    [Fact]
    public async Task Entfernen_raeumt_Paket_Entpacktes_und_Vermerk_weg()
    {
        var source = Source(new FakeDownloader(PackageBytes), new FakeExtractor());
        var manager = new ModelPackageManager([source], new NoMetadata());
        await manager.InstallAsync(manager.DescribeDownload(HuginPackage.Id).Confirm());
        Directory.Exists(source.Folder).Should().BeTrue();

        await manager.RemoveAsync(HuginPackage.Id);

        Directory.Exists(source.Folder).Should().BeFalse();
        (await manager.GetStatusAsync(HuginPackage.Id)).State.Should().Be(ModelPackageState.NotInstalled);
    }

    [Fact]
    public async Task Ein_vorgegebener_Ordner_wird_nur_angezeigt_und_geprueft()
    {
        var bin = Path.Combine(_root, "vorgegeben", "Hugin", "bin");
        Directory.CreateDirectory(bin);
        foreach (var tool in HuginPackage.RequiredTools)
        {
            File.WriteAllBytes(Path.Combine(bin, tool + ".exe"), [0x4D, 0x5A]);
        }

        var source = Source(new FakeDownloader(PackageBytes), new FakeExtractor(), overrideDir: bin);

        source.IsOverridden.Should().BeTrue();
        source.Capabilities.Should().Be(ModelPackageCapabilities.Verify);
        source.ComputeStatus().State.Should().Be(ModelPackageState.Installed);
        source.ToolDirectory.Should().Be(bin);
        (await source.VerifyAsync(null, CancellationToken.None)).Ok.Should().BeTrue();
        var remove = () => source.RemoveAsync(CancellationToken.None);
        await remove.Should().ThrowAsync<ModelPackageException>();
        Directory.Exists(bin).Should().BeTrue();
    }

    [Fact]
    public async Task Download_folgt_Weiterleitungen_und_bricht_bei_einer_Webseite_ab()
    {
        using var server = new MiniHttpServer(PackageBytes);
        var downloader = new HttpModelDownloader();
        var target = Path.Combine(_root, "geladen.bin");
        Directory.CreateDirectory(_root);

        await downloader.DownloadAsync(server.Uri("/projects/x/download"), target, PackageBytes.Length, null, CancellationToken.None);

        File.ReadAllBytes(target).Should().Equal(PackageBytes);
        server.Paths.Should().Equal("/projects/x/download", "/mirror/paket.msi");

        var page = () => downloader.DownloadAsync(server.Uri("/seite"), target + "2", PackageBytes.Length, null, CancellationToken.None);
        (await page.Should().ThrowAsync<ModelPackageException>()).Which.Message.Should().Contain("Webseite");
    }

    [Fact]
    public async Task Vorhandenes_fremdes_Paket_das_sich_nicht_ersetzen_laesst_wird_nie_entpackt()
    {
        // S3: gleiche Größe, falscher Inhalt, schreibgeschützt — bis 0.5.58 schluckte das Löschen den Fehler und msiexec /a lief auf dem
        // ungeprüften Paket
        var extractor = new FakeExtractor();
        var source = Source(new FakeDownloader(PackageBytes), extractor);
        Directory.CreateDirectory(source.Folder);
        var foreign = (byte[])PackageBytes.Clone();
        foreign[20] ^= 0x33;
        var msi = Path.Combine(source.Folder, HuginPackage.MsiName);
        File.WriteAllBytes(msi, foreign);
        File.SetAttributes(msi, FileAttributes.ReadOnly);
        try
        {
            var manager = new ModelPackageManager([source], new NoMetadata());
            var act = () => manager.InstallAsync(manager.DescribeDownload(HuginPackage.Id).Confirm());
            (await act.Should().ThrowAsync<ModelPackageException>()).Which.Message.Should().Contain("Prüfsumme");
            extractor.Calls.Should().BeEmpty("nie ein ungeprüftes Paket entpacken");
        }
        finally
        {
            File.SetAttributes(msi, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task Bereit_erst_mit_positivem_Pruef_Vermerk()
    {
        // S3: scheiterte die Prüfung nach dem Entpacken, galt das Paket als „geladen, nicht geprüft“ und Hugin als bereit
        var source = Source(new FakeDownloader(PackageBytes), new FakeExtractor());
        var manager = new ModelPackageManager([source], new NoMetadata());
        await manager.InstallAsync(manager.DescribeDownload(HuginPackage.Id).Confirm());
        source.ComputeReadiness().State.Should().Be(ModelPackageState.Installed);

        File.Delete(source.ManifestPath);
        var unverified = source.ComputeReadiness();
        unverified.State.Should().Be(ModelPackageState.Broken);
        unverified.Detail.Should().Contain("geprüft");

        (await manager.VerifyAsync(HuginPackage.Id)).Ok.Should().BeTrue();
        source.ComputeReadiness().State.Should().Be(ModelPackageState.Installed, "nach erfolgreicher Prüfung wieder bereit");
    }

    [Fact]
    public async Task Laden_meldet_sich_erst_nach_der_Pruefung_als_bereit()
    {
        // Review 0.5.59: die Meldung nach dem Entpacken kam vor dem Prüf-Vermerk („nicht geprüft“), danach keine mehr — das Fenster
        // „Zusammenfügen“ stellte auf die eigene Kette um und sah Hugin bis zum nächsten Öffnen als nicht bereit
        var messenger = new StrongReferenceMessenger();
        var states = new List<ModelPackageState>();
        messenger.Register<object, ModelPackageChangedMessage>(new object(), (_, m) => states.Add(m.State));
        var source = new HuginPackageSource(new ModelStorage(Path.Combine(_root, "models")), new FakeDownloader(PackageBytes), new FakeExtractor(),
            messenger: messenger, definition: TestDefinition());
        var manager = new ModelPackageManager([source], new NoMetadata());

        await manager.InstallAsync(manager.DescribeDownload(HuginPackage.Id).Confirm());

        states.Should().NotBeEmpty().And.NotContain(ModelPackageState.Broken);
        states[^1].Should().Be(ModelPackageState.Installed);
    }

    [Fact]
    public async Task Entfernen_waehrend_ein_Werkzeug_laeuft_loescht_nichts_halb()
    {
        // S12: ein laufendes Werkzeug hält seine Datei offen — Entfernen benennt den Ordner zuerst um; geht das nicht, bleibt alles, wie es war
        var source = Source(new FakeDownloader(PackageBytes), new FakeExtractor());
        var manager = new ModelPackageManager([source], new NoMetadata());
        await manager.InstallAsync(manager.DescribeDownload(HuginPackage.Id).Confirm());
        var nona = Path.Combine(source.ToolDirectory!, "nona.exe");
        using (new FileStream(nona, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var act = () => manager.RemoveAsync(HuginPackage.Id);
            (await act.Should().ThrowAsync<ModelPackageException>()).Which.Message.Should().Contain("in Benutzung");
            HuginPackage.RequiredTools.Should().OnlyContain(t => File.Exists(Path.Combine(source.ToolDirectory!, t + ".exe")), "kein halb gelöschter Ordner");
        }

        await manager.RemoveAsync(HuginPackage.Id);
        Directory.Exists(source.Folder).Should().BeFalse();
    }

    [Fact]
    public async Task Ein_gesperrter_Rest_eines_frueheren_Entfernens_sperrt_kein_weiteres()
    {
        // Review 0.5.59: ein nicht löschbarer Ordner „.remove“ (Virenscanner) ließ jedes weitere Entfernen mit „in Benutzung“ scheitern
        var source = Source(new FakeDownloader(PackageBytes), new FakeExtractor());
        var manager = new ModelPackageManager([source], new NoMetadata());
        await manager.InstallAsync(manager.DescribeDownload(HuginPackage.Id).Confirm());
        var rest = Directory.CreateDirectory(Path.Combine(source.Folder, HuginPackage.ExtractFolder + ".remove")).FullName;
        var locked = Path.Combine(rest, "gesperrt.dll");
        File.WriteAllText(locked, "x");
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await manager.InstallAsync(manager.DescribeDownload(HuginPackage.Id).Confirm()); // neu entpacken räumt den alten Ordner beiseite
            source.ComputeReadiness().State.Should().Be(ModelPackageState.Installed);
        }
    }

    private sealed class FakeDownloader(byte[] bytes) : IModelDownloader
    {
        public List<Uri> Requests { get; } = [];

        public async Task DownloadAsync(Uri source, string target, long expectedSize, IProgress<long>? progress, CancellationToken ct)
        {
            Requests.Add(source);
            await File.WriteAllBytesAsync(target, bytes, ct);
            progress?.Report(bytes.Length);
        }
    }

    /// <summary>Ersatz für <c>msiexec /a</c>: legt die Ordner wie das echte Paket an (Werkzeuge leer).</summary>
    private sealed class FakeExtractor : IMsiExtractor
    {
        public IReadOnlyList<string> Tools { get; init; } = HuginPackage.RequiredTools;

        public List<(string Msi, string Target)> Calls { get; } = [];

        public Task ExtractAsync(string msiPath, string targetDir, CancellationToken ct)
        {
            Calls.Add((msiPath, targetDir));
            var bin = Path.Combine(targetDir, HuginPackage.BinRelative);
            Directory.CreateDirectory(bin);
            Directory.CreateDirectory(Path.Combine(targetDir, HuginPackage.RuntimeRelative));
            foreach (var tool in Tools)
            {
                File.WriteAllBytes(Path.Combine(bin, tool + ".exe"), [0x4D, 0x5A]);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class NoMetadata : IModelMetadataClient
    {
        public Task<string> GetStringAsync(Uri uri, CancellationToken ct) => throw new InvalidOperationException("kein Netz in Tests");
    }

    /// <summary>Kleiner HTTP-Server auf 127.0.0.1: „/projects/…/download“ leitet (302) auf „/mirror/paket.msi“ weiter, „/seite“ ist HTML.</summary>
    private sealed class MiniHttpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly byte[] _body;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public MiniHttpServer(byte[] body)
        {
            _body = body;
            _listener.Start();
            _loop = Task.Run(LoopAsync);
        }

        public List<string> Paths { get; } = [];

        private int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public Uri Uri(string path) => new($"http://127.0.0.1:{Port}{path}");

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    return;
                }

                using (client)
                {
                    var stream = client.GetStream();
                    var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var line = await reader.ReadLineAsync() ?? string.Empty;
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync()))
                    {
                    }

                    var path = line.Split(' ').ElementAtOrDefault(1) ?? "/";
                    lock (Paths)
                    {
                        Paths.Add(path);
                    }

                    byte[] head, body;
                    if (path.EndsWith("/download", StringComparison.Ordinal))
                    {
                        body = [];
                        head = Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: {Uri("/mirror/paket.msi")}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    }
                    else if (path == "/seite")
                    {
                        body = Encoding.ASCII.GetBytes("<!DOCTYPE html><html><body>Warten …</body></html>");
                        head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    }
                    else
                    {
                        body = _body;
                        head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    }

                    await stream.WriteAsync(head);
                    await stream.WriteAsync(body);
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            {
                _loop.Wait(2000);
            }
            catch (AggregateException)
            {
            }

            _stop.Dispose();
        }
    }
}
