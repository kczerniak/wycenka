using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Wycenka.App.Services;
using Wycenka.App.ViewModels;
using Wycenka.App.Views;

namespace Wycenka.App.Tests;

public class AktualizacjeTests : IDisposable
{
    private const string Prefiks = "https://github.com/kczerniak/wycenka/releases/download/";
    private readonly string _katalog = Directory.CreateTempSubdirectory("wycenka-akt").FullName;

    public void Dispose() => Directory.Delete(_katalog, recursive: true);

    /// <summary>GitHub na niby: jedno wydanie z podanymi plikami.</summary>
    private sealed class SztucznyGitHub(string wersja, Dictionary<string, byte[]> pliki) : HttpMessageHandler
    {
        public string? ZlaSuma { get; init; }
        public string PrefiksUrl { get; init; } = Prefiks;
        public List<string> Zapytania { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage z, CancellationToken ct)
        {
            var url = z.RequestUri!.ToString();
            Zapytania.Add(url);
            if (url.StartsWith("https://api.github.com/"))
                return Odp(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    tag_name = "v" + wersja,
                    assets = pliki.Select(p => new
                    {
                        name = p.Key,
                        size = p.Value.Length,
                        digest = "sha256:" + (ZlaSuma ?? Convert.ToHexStringLower(SHA256.HashData(p.Value))),
                        browser_download_url = $"{PrefiksUrl}v{wersja}/{p.Key}",
                    }),
                })));
            return Odp(pliki[url[(url.LastIndexOf('/') + 1)..]]);
        }

        private static Task<HttpResponseMessage> Odp(byte[] tresc) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tresc) });
    }

    private static readonly byte[] Exe = Encoding.UTF8.GetBytes(new string('x', 300_000));

    private static Dictionary<string, byte[]> Pliki() => new()
    {
        ["Wycenka-win-x64.exe"] = Exe,
        ["Wycenka-win-arm64.exe"] = [1, 2, 3],
        ["Wycenka-linux-x64.tar.gz"] = Archiwum(),
        ["wycenka-bin-0.9.0-1-x86_64.pkg.tar.zst"] = [4, 5, 6],
    };

    private static byte[] Archiwum()
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
        using (var tar = new TarWriter(gz))
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "wycenka/"));
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "wycenka/wycenka.png") { DataStream = new MemoryStream([9]) });
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "wycenka/Wycenka") { DataStream = new MemoryStream(Exe) });
        }
        return ms.ToArray();
    }

    private AktualizatorGitHub Nowy(HttpMessageHandler h, KanalAktualizacji kanal, string wersja = "0.4.0") =>
        new(new HttpClient(h), wersja, Path.Combine(_katalog, "Wycenka.exe"), Path.Combine(_katalog, "pobrane"), kanal);

    [Theory]
    [InlineData("v0.4.1", "0.4.0", true)]
    [InlineData("0.10.0", "0.9.0", true)]
    [InlineData("0.4.0", "0.4.0", false)]
    [InlineData("0.3.1", "0.4.0", false)]
    [InlineData("0.4.0", "0.4.0-test.1", true)]
    [InlineData("0.3.1", "0.4.0-test.1", false)]
    [InlineData("0.4.0-test.2", "0.4.0", false)]
    [InlineData("śmieci", "0.4.0", false)]
    public void Porownanie_wersji(string nowa, string obecna, bool nowsza) =>
        Assert.Equal(nowsza, AktualizatorGitHub.CzyNowsza(nowa, obecna));

    [Theory]
    [InlineData(KanalAktualizacji.WindowsX64, "Wycenka-win-x64.exe")]
    [InlineData(KanalAktualizacji.WindowsArm64, "Wycenka-win-arm64.exe")]
    [InlineData(KanalAktualizacji.LinuxArchiwum, "Wycenka-linux-x64.tar.gz")]
    [InlineData(KanalAktualizacji.Pacman, "wycenka-bin-0.9.0-1-x86_64.pkg.tar.zst")]
    public async Task Wybiera_plik_dla_systemu(KanalAktualizacji kanal, string plik)
    {
        var w = await Nowy(new SztucznyGitHub("0.9.0", Pliki()), kanal).SprawdzAsync(TestContext.Current.CancellationToken);
        Assert.Equal(("0.9.0", plik), (w!.Wersja, w.NazwaPliku));
    }

    [Fact]
    public async Task Pobiera_raz_i_sprawdza_sume()
    {
        var ct = TestContext.Current.CancellationToken;
        var gh = new SztucznyGitHub("0.9.0", Pliki());
        var a = Nowy(gh, KanalAktualizacji.WindowsX64);
        var w = (await a.SprawdzAsync(ct))!;
        var postep = new List<int>();

        var plik = await a.PobierzAsync(w, postep.Add, ct);
        Assert.Equal(Exe, await File.ReadAllBytesAsync(plik, ct));
        Assert.Equal(100, postep[^1]);
        Assert.Equal(plik, await a.PobierzAsync(w, null, ct));            // drugi raz z dysku
        Assert.Equal(2, gh.Zapytania.Count);
    }

    [Fact]
    public async Task Uszkodzony_plik_jest_odrzucany_i_nie_zostaje_na_dysku()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = Nowy(new SztucznyGitHub("0.9.0", Pliki()) { ZlaSuma = new string('0', 64) }, KanalAktualizacji.WindowsX64);
        var w = (await a.SprawdzAsync(ct))!;
        await Assert.ThrowsAsync<InvalidDataException>(() => a.PobierzAsync(w, null, ct));
        Assert.Empty(Directory.GetFiles(Path.Combine(_katalog, "pobrane")));
    }

    [Fact]
    public async Task Obcy_adres_pobierania_jest_odrzucany()
    {
        var a = Nowy(new SztucznyGitHub("0.9.0", Pliki()) { PrefiksUrl = "https://example.com/" }, KanalAktualizacji.WindowsX64);
        await Assert.ThrowsAsync<InvalidDataException>(() => a.SprawdzAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Z_archiwum_linuksowego_wyciaga_uruchamialny_program()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = Nowy(new SztucznyGitHub("0.9.0", Pliki()), KanalAktualizacji.LinuxArchiwum);
        var program = await a.PobierzAsync((await a.SprawdzAsync(ct))!, null, ct);
        Assert.Equal(Exe, await File.ReadAllBytesAsync(program, ct));
        if (!OperatingSystem.IsWindows())
            Assert.True(File.GetUnixFileMode(program).HasFlag(UnixFileMode.UserExecute));
    }

    [Fact]
    public async Task Gdy_wersja_jest_najnowsza_sprzata_pobrane_pliki()
    {
        var pobrane = Directory.CreateDirectory(Path.Combine(_katalog, "pobrane")).FullName;
        File.WriteAllText(Path.Combine(pobrane, "0.4.0-Wycenka-win-x64.exe"), "stare");
        Assert.Null(await Nowy(new SztucznyGitHub("0.4.0", Pliki()), KanalAktualizacji.WindowsX64)
            .SprawdzAsync(TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(pobrane));
    }

    [Fact]
    public void Podmiana_zastepuje_program_a_przy_bledzie_zostawia_stary()
    {
        var (nowy, cel) = (Path.Combine(_katalog, "nowy.exe"), Path.Combine(_katalog, "Wycenka.exe"));
        File.WriteAllText(nowy, "nowa wersja");
        File.WriteAllText(cel, "stara wersja");

        Assert.False(InstalatorAktualizacji.Podmien(Path.Combine(_katalog, "brak.exe"), cel, TimeSpan.Zero));
        Assert.Equal("stara wersja", File.ReadAllText(cel));
        Assert.True(InstalatorAktualizacji.Podmien(nowy, cel, TimeSpan.Zero));
        Assert.Equal("nowa wersja", File.ReadAllText(cel));
        Assert.False(File.Exists(cel + ".nowa"));
    }

    // ------------------------------------------------------------ przycisk i automat

    private sealed class SztucznyAktualizator(NowaWersja? nowa, KanalAktualizacji kanal = KanalAktualizacji.WindowsX64) : IAktualizator
    {
        public KanalAktualizacji Kanal => kanal;
        public string PowodBraku => "Powód.";
        public bool BezInternetu { get; init; }
        public int Sprawdzenia { get; private set; }
        public List<(string Plik, bool Ponownie, string? Kosztorys)> Instalacje { get; } = [];

        public Task<NowaWersja?> SprawdzAsync(CancellationToken ct)
        {
            Sprawdzenia++;
            return BezInternetu ? throw new HttpRequestException("brak sieci") : Task.FromResult(nowa);
        }

        public Task<string> PobierzAsync(NowaWersja w, Action<int>? postep, CancellationToken ct) => Task.FromResult("/pobrane/nowa.exe");
        public void ZainstalujPoZamknieciu(string plik, bool ponownie, string? kosztorys) => Instalacje.Add((plik, ponownie, kosztorys));
    }

    private static readonly NowaWersja Nowa = new("99.0.0", AktualizatorGitHub.Strona, "Wycenka-win-x64.exe", Prefiks + "x", 1, "00");

    private (MainViewModel Vm, SztuczneDialogi D, List<string> Zamkniecia) Program(IAktualizator a)
    {
        var d = new SztuczneDialogi();
        var vm = new MainViewModel(UstawieniaAplikacji.Wczytaj(Path.Combine(_katalog, "u.json"))) { Aktualizator = a, Dialogi = d };
        var zamkniecia = new List<string>();
        vm.ZamknijProgram += () => zamkniecia.Add("zamknij");
        return (vm, d, zamkniecia);
    }

    [Fact]
    public async Task Przycisk_gdy_wersja_jest_najnowsza()
    {
        var (vm, d, zamkniecia) = Program(new SztucznyAktualizator(null));
        await vm.AktualizujCommand.ExecuteAsync(null);
        Assert.Contains("najnowszą wersję", Assert.Single(d.Komunikaty));
        Assert.Equal("Sprawdź aktualizacje", vm.TekstAktualizacji);
        Assert.Empty(zamkniecia);
    }

    [Fact]
    public async Task Przycisk_instaluje_i_uruchamia_ponownie_z_tym_samym_kosztorysem()
    {
        var a = new SztucznyAktualizator(Nowa);
        var (vm, _, zamkniecia) = Program(a);
        await vm.OtworzPlikAsync(Sciezki.Przyklad());
        await vm.AktualizujCommand.ExecuteAsync(null);
        Assert.Equal([("/pobrane/nowa.exe", true, Path.GetFullPath(Sciezki.Przyklad()))], a.Instalacje);
        Assert.Single(zamkniecia);

        vm.PoZamknieciu();                       // zamknięcie okna nie zleca instalacji drugi raz
        Assert.Single(a.Instalacje);
    }

    [Fact]
    public async Task Anulowanie_zapisu_zmian_przerywa_instalacje()
    {
        var a = new SztucznyAktualizator(Nowa);
        var (vm, _, zamkniecia) = Program(a);
        vm.Kosztorys.Nazwa = "Zmieniony";        // SztuczneDialogi na pytanie o zapis odpowiadają „Anuluj”
        await vm.AktualizujCommand.ExecuteAsync(null);
        Assert.Empty(a.Instalacje);
        Assert.Empty(zamkniecia);
        Assert.True(vm.AktualizacjaCzeka);
    }

    [Fact]
    public async Task Automat_pobiera_w_tle_i_instaluje_po_zamknieciu()
    {
        var a = new SztucznyAktualizator(Nowa);
        var (vm, d, zamkniecia) = Program(a);
        await vm.AktualizujWTleAsync();
        Assert.Equal("Zainstaluj 99.0.0", vm.TekstAktualizacji);
        Assert.Empty(d.Komunikaty);
        Assert.Empty(a.Instalacje);
        Assert.Empty(zamkniecia);

        vm.PoZamknieciu();
        Assert.Equal([("/pobrane/nowa.exe", false, null)], a.Instalacje);
    }

    [Fact]
    public async Task Wylaczony_automat_nie_laczy_sie_i_jest_zapamietany()
    {
        var a = new SztucznyAktualizator(Nowa);
        var (vm, _, _) = Program(a);
        Assert.True(vm.AktualizujAutomatycznie);
        vm.AktualizujAutomatycznie = false;
        await vm.AktualizujWTleAsync();
        vm.PoZamknieciu();
        Assert.Equal(0, a.Sprawdzenia);
        Assert.Empty(a.Instalacje);
        Assert.False(UstawieniaAplikacji.Wczytaj(Path.Combine(_katalog, "u.json")).AktualizujAutomatycznie);
    }

    [Fact]
    public async Task Paczka_pacmana_czeka_na_klikniecie()
    {
        var a = new SztucznyAktualizator(Nowa, KanalAktualizacji.Pacman);
        var (vm, _, _) = Program(a);
        await vm.AktualizujWTleAsync();
        Assert.True(vm.AktualizacjaCzeka);
        vm.PoZamknieciu();
        Assert.Empty(a.Instalacje);              // bez kliknięcia nie wyskakuje okno z hasłem
    }

    [Fact]
    public async Task Brak_internetu_w_tle_jest_cichy_a_przy_kliknieciu_opisany()
    {
        var (vm, d, _) = Program(new SztucznyAktualizator(null) { BezInternetu = true });
        await vm.AktualizujWTleAsync();
        Assert.Empty(d.Komunikaty);
        await vm.AktualizujCommand.ExecuteAsync(null);
        Assert.Contains("połączenie z internetem", Assert.Single(d.Komunikaty));
        Assert.True(vm.AktualizujCommand.CanExecute(null));
    }

    [Fact]
    public async Task Kopia_bez_samoaktualizacji_otwiera_strone_wydan()
    {
        var (vm, d, _) = Program(new SztucznyAktualizator(Nowa, KanalAktualizacji.Brak));
        await vm.AktualizujCommand.ExecuteAsync(null);
        Assert.Equal(AktualizatorGitHub.Strona, d.OtwartaStrona!.ToString());
    }

    [Fact]
    public async Task Nieudana_instalacja_paczki_podaje_polecenie_do_terminala()
    {
        var (vm, d, _) = Program(new SztucznyAktualizator(Nowa, KanalAktualizacji.Pacman));
        await vm.PokazNieudanaAsync("/pobrane/w.pkg.tar.zst");
        Assert.Contains("sudo pacman -U '/pobrane/w.pkg.tar.zst'", Assert.Single(d.Komunikaty));
    }

    [AvaloniaFact]
    public async Task Przycisk_na_pasku_wyroznia_sie_gdy_czeka_aktualizacja()
    {
        var (vm, _, _) = Program(new SztucznyAktualizator(Nowa));
        var okno = new MainWindow { DataContext = vm };
        vm.Aktualizator = new SztucznyAktualizator(Nowa);
        okno.WindowState = WindowState.Normal;
        okno.Width = 960;                        // najmniejsza dozwolona szerokość okna
        okno.Height = 600;
        okno.Show();
        Dispatcher.UIThread.RunJobs();
        var przycisk = okno.FindControl<Button>("PrzyciskAktualizacji")!;
        Assert.Equal("Sprawdź aktualizacje", przycisk.Content);
        Assert.DoesNotContain("accent", przycisk.Classes);

        await vm.AktualizujWTleAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Zainstaluj 99.0.0", przycisk.Content);
        Assert.Contains("accent", przycisk.Classes);

        var katalog = Environment.GetEnvironmentVariable("WYCENKA_ZRZUTY") ?? Path.Combine(AppContext.BaseDirectory, "zrzuty");
        Directory.CreateDirectory(katalog);
        okno.CaptureRenderedFrame()!.Save(Path.Combine(katalog, "aktualizacja.png"), new PngBitmapEncoderOptions());
        okno.Close();
    }
}
