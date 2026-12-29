using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Wycenka.App.Services;

/// <summary>Wydanie nowsze od działającego programu, z plikiem pasującym do tego komputera.</summary>
public sealed record NowaWersja(string Wersja, string Strona, string NazwaPliku, string Url, long Rozmiar, string Sha256);

/// <summary>Skąd pochodzi ta kopia programu – od tego zależy, jaki plik pobrać i jak go zainstalować.</summary>
public enum KanalAktualizacji
{
    /// <summary>Ta kopia nie umie się sama zaktualizować (np. uruchomiona ze źródeł).</summary>
    Brak,
    WindowsX64,
    WindowsArm64,
    LinuxArchiwum,
    Pacman,
}

public interface IAktualizator
{
    KanalAktualizacji Kanal { get; }

    /// <summary>Wyjaśnienie dla użytkownika, gdy <see cref="Kanal"/> to Brak.</summary>
    string PowodBraku { get; }

    /// <summary>Zwraca nowszą wersję albo null, gdy zainstalowana jest najnowsza.</summary>
    Task<NowaWersja?> SprawdzAsync(CancellationToken ct = default);

    /// <summary>Pobiera plik, sprawdza sumę kontrolną i zwraca ścieżkę gotową do instalacji.</summary>
    Task<string> PobierzAsync(NowaWersja wersja, Action<int>? postep = null, CancellationToken ct = default);

    /// <summary>Uruchamia instalację, która poczeka na zamknięcie tego programu.</summary>
    void ZainstalujPoZamknieciu(string plik, bool uruchomPonownie, string? kosztorys);
}

/// <summary>Aktualizacje z wydań na GitHubie.</summary>
public sealed class AktualizatorGitHub(
    HttpClient http, string wersjaProgramu, string sciezkaProgramu, string katalog,
    KanalAktualizacji kanal, string powodBraku = "") : IAktualizator
{
    public const string Strona = "https://github.com/kczerniak/wycenka/releases/latest";
    private const string Api = "https://api.github.com/repos/kczerniak/wycenka/releases/latest";
    private const string PrefiksPlikow = "https://github.com/kczerniak/wycenka/releases/download/";
    private const long MaksRozmiar = 500L * 1024 * 1024;

    public KanalAktualizacji Kanal => kanal;
    public string PowodBraku => powodBraku;

    /// <summary>Tworzy aktualizator dla działającego programu.</summary>
    public static AktualizatorGitHub Utworz(string wersja)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Wycenka");
        var program = Environment.ProcessPath ?? "";
        var katalog = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            "Wycenka", "aktualizacja");
        var (kanal, powod) = RozpoznajKanal(program);
        return new AktualizatorGitHub(http, wersja, program, katalog, kanal, powod);
    }

    private static (KanalAktualizacji, string) RozpoznajKanal(string program)
    {
#pragma warning disable IL3000 // pusta ścieżka oznacza właśnie program w jednym pliku
        var jedenPlik = string.IsNullOrEmpty(typeof(AktualizatorGitHub).Assembly.Location);
#pragma warning restore IL3000
        if (!jedenPlik || program.Length == 0)
            return (KanalAktualizacji.Brak, "Program działa ze źródeł.");

        if (OperatingSystem.IsLinux() && program.StartsWith("/usr/", StringComparison.Ordinal))
        {
            if (!File.Exists("/usr/bin/pacman"))
                return (KanalAktualizacji.Brak, "Programem zarządza menedżer pakietów systemu.");
            return File.Exists("/usr/bin/pkexec")
                ? (KanalAktualizacji.Pacman, "")
                : (KanalAktualizacji.Brak, "Do aktualizacji z programu potrzebny jest pakiet polkit.");
        }

        var kanal = (OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), RuntimeInformation.ProcessArchitecture) switch
        {
            (true, _, Architecture.X64) => KanalAktualizacji.WindowsX64,
            (true, _, Architecture.Arm64) => KanalAktualizacji.WindowsArm64,
            (_, true, Architecture.X64) => KanalAktualizacji.LinuxArchiwum,
            _ => KanalAktualizacji.Brak,
        };
        if (kanal == KanalAktualizacji.Brak)
            return (kanal, "Dla tego systemu nie ma gotowych wydań.");
        return MoznaZapisywac(Path.GetDirectoryName(program)!)
            ? (kanal, "")
            : (KanalAktualizacji.Brak, "Program leży w folderze, w którym nie można zapisywać.");
    }

    private static bool MoznaZapisywac(string folder)
    {
        try
        {
            var proba = Path.Combine(folder, $".wycenka-{Guid.NewGuid():N}");
            using (new FileStream(proba, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Czy <paramref name="nowa"/> jest nowsza; wydanie jest nowsze od wersji testowej o tym samym numerze.</summary>
    public static bool CzyNowsza(string nowa, string obecna)
    {
        static (Version? Numer, bool Testowa) Rozbij(string w)
        {
            var czesci = w.TrimStart('v').Split('-', 2);
            return (Version.TryParse(czesci[0], out var v) ? v : null, czesci.Length > 1);
        }

        var (n, nTest) = Rozbij(nowa);
        var (o, oTest) = Rozbij(obecna);
        if (n is null || o is null) return false;
        var porownanie = n.CompareTo(o);
        return porownanie > 0 || (porownanie == 0 && oTest && !nTest);
    }

    private bool PasujePlik(string nazwa) => kanal switch
    {
        KanalAktualizacji.WindowsX64 => nazwa == "Wycenka-win-x64.exe",
        KanalAktualizacji.WindowsArm64 => nazwa == "Wycenka-win-arm64.exe",
        KanalAktualizacji.LinuxArchiwum => nazwa == "Wycenka-linux-x64.tar.gz",
        KanalAktualizacji.Pacman => nazwa.StartsWith("wycenka-bin-", StringComparison.Ordinal) &&
                                    nazwa.EndsWith("-x86_64.pkg.tar.zst", StringComparison.Ordinal),
        _ => false,
    };

    public async Task<NowaWersja?> SprawdzAsync(CancellationToken ct = default)
    {
        using var odp = await http.GetAsync(Api, ct);
        odp.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await odp.Content.ReadAsStringAsync(ct));
        var wydanie = json.RootElement;

        var wersja = wydanie.GetProperty("tag_name").GetString()!.TrimStart('v');
        if (!CzyNowsza(wersja, wersjaProgramu))
        {
            // Aktualizacja już za nami – pobrane pliki są niepotrzebne.
            if (Directory.Exists(katalog))
                foreach (var plik in Directory.GetFiles(katalog)) Usun(plik);
            return null;
        }
        if (kanal == KanalAktualizacji.Brak) return new NowaWersja(wersja, Strona, "", "", 0, "");

        foreach (var plik in wydanie.GetProperty("assets").EnumerateArray())
        {
            var nazwa = plik.GetProperty("name").GetString()!;
            if (!PasujePlik(nazwa)) continue;

            var url = plik.GetProperty("browser_download_url").GetString()!;
            var rozmiar = plik.GetProperty("size").GetInt64();
            var suma = plik.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
            if (!url.StartsWith(PrefiksPlikow, StringComparison.Ordinal) || !suma.StartsWith("sha256:", StringComparison.Ordinal) ||
                nazwa != Path.GetFileName(nazwa) || rozmiar is <= 0 or > MaksRozmiar)
                throw new InvalidDataException("Wydanie na GitHubie ma nieoczekiwane dane – aktualizacja przerwana.");
            return new NowaWersja(wersja, Strona, nazwa, url, rozmiar, suma["sha256:".Length..].ToLowerInvariant());
        }
        // Wydanie bez pliku dla tego systemu (np. jeszcze się wgrywa) – jakby go nie było.
        return null;
    }

    public async Task<string> PobierzAsync(NowaWersja w, Action<int>? postep = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(katalog);
        var cel = Path.Combine(katalog, $"{w.Wersja}-{w.NazwaPliku}");
        foreach (var stary in Directory.GetFiles(katalog).Where(p => !Path.GetFileName(p).StartsWith($"{w.Wersja}-", StringComparison.Ordinal)))
            Usun(stary);

        if (!File.Exists(cel) || await SumaAsync(cel, ct) != w.Sha256)
        {
            var czesc = cel + ".part";
            try
            {
                if (await PobierzDoAsync(w, czesc, postep, ct) != w.Sha256)
                    throw new InvalidDataException("Pobrany plik jest uszkodzony (nie zgadza się suma kontrolna).");
                File.Move(czesc, cel, overwrite: true);
            }
            finally
            {
                Usun(czesc);
            }
        }
        return kanal == KanalAktualizacji.LinuxArchiwum ? await RozpakujProgramAsync(cel, w.Wersja, ct) : cel;
    }

    private async Task<string> PobierzDoAsync(NowaWersja w, string sciezka, Action<int>? postep, CancellationToken ct)
    {
        using var odp = await http.GetAsync(w.Url, HttpCompletionOption.ResponseHeadersRead, ct);
        odp.EnsureSuccessStatusCode();
        await using var zrodlo = await odp.Content.ReadAsStreamAsync(ct);
        await using var plik = new FileStream(sciezka, FileMode.Create, FileAccess.Write, FileShare.None);
        using var suma = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var przestoj = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var bufor = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            long razem = 0;
            var ostatni = -1;
            while (true)
            {
                przestoj.CancelAfter(TimeSpan.FromSeconds(60));   // zerwane połączenie nie może wisieć bez końca
                var n = await zrodlo.ReadAsync(bufor, przestoj.Token);
                if (n == 0) break;
                razem += n;
                if (razem > w.Rozmiar) throw new InvalidDataException("Pobrany plik jest większy, niż powinien.");
                suma.AppendData(bufor, 0, n);
                await plik.WriteAsync(bufor.AsMemory(0, n), ct);
                var procent = (int)(razem * 100 / w.Rozmiar);
                if (procent != ostatni) postep?.Invoke(ostatni = procent);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bufor);
        }
        return Convert.ToHexStringLower(suma.GetHashAndReset());
    }

    private static async Task<string> SumaAsync(string plik, CancellationToken ct)
    {
        await using var s = File.OpenRead(plik);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(s, ct));
    }

    private async Task<string> RozpakujProgramAsync(string archiwum, string wersja, CancellationToken ct)
    {
        await using var gz = new GZipStream(File.OpenRead(archiwum), CompressionMode.Decompress);
        await using var tar = new TarReader(gz);
        while (await tar.GetNextEntryAsync(cancellationToken: ct) is { } wpis)
        {
            if (wpis.Name.TrimStart('.', '/') != "wycenka/Wycenka" || wpis.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                continue;
            var program = Path.Combine(katalog, $"{wersja}-Wycenka");
            await wpis.ExtractToFileAsync(program, overwrite: true, ct);
            Uruchamialny(program);
            return program;
        }
        throw new InvalidDataException("W pobranym archiwum nie ma programu.");
    }

    public void ZainstalujPoZamknieciu(string plik, bool uruchomPonownie, string? kosztorys)
    {
        var pid = Environment.ProcessId.ToString();
        var start = new ProcessStartInfo { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(sciezkaProgramu) };
        if (kanal == KanalAktualizacji.Pacman)
        {
            start.FileName = "/bin/sh";
            foreach (var a in (string[])["-c", SkryptPacmana, "wycenka-aktualizacja", pid, plik, uruchomPonownie ? "1" : "0", kosztorys ?? ""])
                start.ArgumentList.Add(a);
        }
        else
        {
            // Instaluje już nowa wersja: starego pliku nie można podmienić, dopóki działa.
            start.FileName = plik;
            foreach (var a in InstalatorAktualizacji.Argumenty(sciezkaProgramu, pid, uruchomPonownie, kosztorys))
                start.ArgumentList.Add(a);
        }
        using var _ = Process.Start(start);
    }

    /// <summary>$1 = pid programu, $2 = paczka, $3 = 1, gdy uruchomić ponownie, $4 = otwarty kosztorys.</summary>
    internal const string SkryptPacmana = """
        while kill -0 "$1" 2>/dev/null; do sleep 0.2; done
        pkexec pacman -U --noconfirm "$2" || export WYCENKA_NIEUDANA_AKTUALIZACJA="$2"
        [ "$3" = 1 ] || exit 0
        if [ -n "$4" ]; then exec /usr/bin/wycenka "$4"; else exec /usr/bin/wycenka; fi
        """;

    internal static void Uruchamialny(string plik)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(plik, (UnixFileMode)0b111_101_101);   // rwxr-xr-x
    }

    private static void Usun(string plik)
    {
        try { File.Delete(plik); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* spróbujemy następnym razem */ }
    }
}

/// <summary>
/// Drugi etap aktualizacji, wykonywany przez pobraną nową wersję: czeka na zamknięcie starego programu,
/// podmienia jego plik i (na życzenie) uruchamia go ponownie z tym samym kosztorysem.
/// UWAGA: starsze wersje wołają ten tryb w nowszych, więc przełącznika i kolejności argumentów
/// nie wolno zmieniać ani usuwać – inaczej zainstalowane programy przestaną się aktualizować.
/// </summary>
public static class InstalatorAktualizacji
{
    private const string Przelacznik = "--zainstaluj-aktualizacje";

    /// <summary>Zmienna środowiskowa z plikiem, którego nie udało się zainstalować – dla uruchomionego ponownie programu.</summary>
    public const string ZmiennaNieudanej = "WYCENKA_NIEUDANA_AKTUALIZACJA";

    /// <summary>Odczytuje (raz) informację o nieudanej instalacji.</summary>
    public static string? OdbierzNieudana()
    {
        var plik = Environment.GetEnvironmentVariable(ZmiennaNieudanej);
        Environment.SetEnvironmentVariable(ZmiennaNieudanej, null);
        return string.IsNullOrEmpty(plik) ? null : plik;
    }

    public static string[] Argumenty(string cel, string pid, bool uruchomPonownie, string? kosztorys) =>
        kosztorys is null
            ? [Przelacznik, cel, pid, uruchomPonownie ? "1" : "0"]
            : [Przelacznik, cel, pid, uruchomPonownie ? "1" : "0", kosztorys];

    public static bool Dotyczy(string[] args) => args.Length >= 4 && args[0] == Przelacznik;

    public static int Uruchom(string[] args)
    {
        var (cel, pid, ponownie) = (args[1], int.Parse(args[2]), args[3] == "1");
        var udaloSie = PoczekajNaKoniec(pid, TimeSpan.FromSeconds(60)) && Podmien(Environment.ProcessPath!, cel, TimeSpan.FromSeconds(20));
        if (ponownie)
        {
            // Nawet gdy podmiana się nie udała, oddajemy użytkownikowi działający (stary) program.
            var start = new ProcessStartInfo(cel) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(cel) };
            if (args.Length > 4) start.ArgumentList.Add(args[4]);
            if (!udaloSie) start.Environment[ZmiennaNieudanej] = Environment.ProcessPath;
            using var _ = Process.Start(start);
        }
        return udaloSie ? 0 : 1;
    }

    private static bool PoczekajNaKoniec(int pid, TimeSpan limit)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.WaitForExit(limit);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return true;   // już się zakończył
        }
    }

    /// <summary>Kopiuje obok celu i dopiero gotowy plik przenosi na jego miejsce, żeby nigdy nie zostawić połówki.</summary>
    public static bool Podmien(string zrodlo, string cel, TimeSpan limit)
    {
        var obok = cel + ".nowa";
        var zegar = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                File.Copy(zrodlo, obok, overwrite: true);
                AktualizatorGitHub.Uruchamialny(obok);
                File.Move(obok, cel, overwrite: true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Windows zwalnia plik chwilę po zamknięciu programu; antywirus też potrafi go przytrzymać.
                if (zegar.Elapsed > limit)
                {
                    try { File.Delete(obok); } catch { /* trudno */ }
                    return false;
                }
                Thread.Sleep(300);
            }
        }
    }
}
