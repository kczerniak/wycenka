using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wycenka.App.Services;

namespace Wycenka.App.ViewModels;

public enum StanAktualizacji
{
    Bezczynny,
    Sprawdzanie,
    Dostepna,
    Pobieranie,
    Pobrana,
}

/// <summary>Sprawdzanie i instalowanie aktualizacji – na żądanie i automatycznie.</summary>
public partial class MainViewModel
{
    private NowaWersja? _nowaWersja;
    private string? _pobranyPlik;
    private bool _instalacjaZlecona;

    /// <summary>Ustawiany przy starcie programu; w testach i projektancie może go nie być.</summary>
    public IAktualizator? Aktualizator { get; set; }

    /// <summary>Prośba do okna o zamknięcie programu (pytanie o zapis już było).</summary>
    public event Action? ZamknijProgram;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TekstAktualizacji), nameof(AktualizacjaCzeka))]
    [NotifyCanExecuteChangedFor(nameof(AktualizujCommand))]
    public partial StanAktualizacji StanAktualizacji { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TekstAktualizacji))]
    public partial int PostepPobierania { get; set; }

    /// <summary>Napis na przycisku aktualizacji.</summary>
    public string TekstAktualizacji => StanAktualizacji switch
    {
        StanAktualizacji.Sprawdzanie => "Sprawdzam…",
        StanAktualizacji.Pobieranie => $"Pobieram {_nowaWersja?.Wersja}… {PostepPobierania}%",
        StanAktualizacji.Dostepna or StanAktualizacji.Pobrana => $"Zainstaluj {_nowaWersja?.Wersja}",
        _ => "Sprawdź aktualizacje",
    };

    public bool AktualizacjaCzeka => StanAktualizacji is StanAktualizacji.Dostepna or StanAktualizacji.Pobrana;

    public bool AktualizujAutomatycznie
    {
        get => _ustawienia.AktualizujAutomatycznie;
        set
        {
            if (_ustawienia.AktualizujAutomatycznie == value) return;
            _ustawienia.AktualizujAutomatycznie = value;
            _ustawienia.Zapisz();
            OnPropertyChanged();
        }
    }

    private bool MoznaAktualizowac() =>
        StanAktualizacji is not (StanAktualizacji.Sprawdzanie or StanAktualizacji.Pobieranie) && !_instalacjaZlecona;

    /// <summary>Przycisk: sprawdza, a gdy jest nowa wersja – po potwierdzeniu instaluje i uruchamia ponownie.</summary>
    [RelayCommand(CanExecute = nameof(MoznaAktualizowac))]
    private async Task Aktualizuj()
    {
        if (Aktualizator is not { } a || Dialogi is not { } d) return;
        try
        {
            if (_nowaWersja is null && !await SprawdzAsync(a))
            {
                await d.KomunikatAsync("Aktualizacje", $"Masz najnowszą wersję programu ({Wersja}).");
                return;
            }

            var nowa = _nowaWersja!;
            if (a.Kanal == KanalAktualizacji.Brak)
            {
                if (await d.PotwierdzAsync("Aktualizacje",
                        $"Dostępna jest wersja {nowa.Wersja} (masz {Wersja}).\n\n{a.PowodBraku} " +
                        "Nową wersję trzeba pobrać ręcznie.\n\nOtworzyć stronę pobierania?"))
                    await d.OtworzStroneAsync(new Uri(nowa.Strona));
                return;
            }

            var poZamknieciu = StanAktualizacji == StanAktualizacji.Pobrana && AktualizujAutomatycznie;
            if (!await d.PotwierdzAsync("Aktualizacje",
                    $"Dostępna jest wersja {nowa.Wersja} (masz {Wersja}).\n\n" +
                    "Zainstalować teraz? Program uruchomi się ponownie z tym samym kosztorysem." +
                    (a.Kanal == KanalAktualizacji.Pacman ? " System zapyta o hasło." : "") +
                    (poZamknieciu ? "\n\nJeśli wybierzesz „Nie”, zainstaluje się sama po zamknięciu programu." : "")))
                return;

            var plik = _pobranyPlik ?? await PobierzAsync(a, nowa);
            if (!await PotwierdzPorzucenieAsync()) return;

            a.ZainstalujPoZamknieciu(plik, uruchomPonownie: true, SciezkaPliku is null ? null : Path.GetFullPath(SciezkaPliku));
            _instalacjaZlecona = true;
            ZamknijProgram?.Invoke();
        }
        catch (Exception ex)
        {
            StanAktualizacji = _nowaWersja is null ? StanAktualizacji.Bezczynny
                : _pobranyPlik is null ? StanAktualizacji.Dostepna : StanAktualizacji.Pobrana;
            if (ex is HttpRequestException or OperationCanceledException)
                await d.KomunikatAsync("Aktualizacje",
                    "Nie udało się połączyć z GitHubem. Sprawdź połączenie z internetem i spróbuj ponownie.");
            else
                await PokazBlad("Aktualizacja się nie udała.", ex);
        }
    }

    /// <summary>
    /// Przy starcie: po cichu sprawdza i pobiera nową wersję. Instalacja następuje dopiero po zamknięciu programu.
    /// Paczka pacmana wymaga hasła, więc tam tylko pokazujemy, że aktualizacja czeka.
    /// </summary>
    public async Task AktualizujWTleAsync()
    {
        if (Aktualizator is not { } a || a.Kanal == KanalAktualizacji.Brak || !AktualizujAutomatycznie) return;
        try
        {
            if (!await SprawdzAsync(a)) return;
            if (a.Kanal == KanalAktualizacji.Pacman)
            {
                Status = $"Dostępna jest nowa wersja {_nowaWersja!.Wersja}";
                return;
            }
            await PobierzAsync(a, _nowaWersja!);
            Status = $"Wersja {_nowaWersja!.Wersja} jest pobrana – zainstaluje się po zamknięciu programu";
        }
        catch (Exception)
        {
            // Brak internetu albo kłopot z GitHubem nie może przeszkadzać w pracy.
            StanAktualizacji = _nowaWersja is null ? StanAktualizacji.Bezczynny : StanAktualizacji.Dostepna;
        }
    }

    /// <summary>Po ponownym uruchomieniu wyjaśnia, dlaczego program jest nadal w starej wersji.</summary>
    public Task PokazNieudanaAsync(string plik) =>
        Dialogi?.KomunikatAsync("Aktualizacje", Aktualizator?.Kanal == KanalAktualizacji.Pacman
            ? "Aktualizacja nie została zainstalowana: hasło nie zostało podane albo system nie ma okna, w którym można je wpisać.\n\n" +
              $"Możesz ją zainstalować w terminalu:\n\nsudo pacman -U '{plik}'"
            : "Nie udało się podmienić pliku programu. Zamknij inne okna Wycenki i spróbuj ponownie przyciskiem „Zainstaluj”.")
        ?? Task.CompletedTask;

    /// <summary>Wywoływane po zamknięciu okna: instaluje pobraną wersję bez ponownego uruchamiania.</summary>
    public void PoZamknieciu()
    {
        if (_instalacjaZlecona || !AktualizujAutomatycznie || _pobranyPlik is null || Aktualizator is not { } a ||
            a.Kanal == KanalAktualizacji.Pacman) return;
        _instalacjaZlecona = true;
        try { a.ZainstalujPoZamknieciu(_pobranyPlik, uruchomPonownie: false, null); }
        catch (Exception) { /* spróbuje przy następnym zamknięciu */ }
    }

    private async Task<bool> SprawdzAsync(IAktualizator a)
    {
        StanAktualizacji = StanAktualizacji.Sprawdzanie;
        _nowaWersja = await a.SprawdzAsync();
        StanAktualizacji = _nowaWersja is null ? StanAktualizacji.Bezczynny : StanAktualizacji.Dostepna;
        return _nowaWersja is not null;
    }

    private async Task<string> PobierzAsync(IAktualizator a, NowaWersja nowa)
    {
        PostepPobierania = 0;
        StanAktualizacji = StanAktualizacji.Pobieranie;
        _pobranyPlik = await a.PobierzAsync(nowa, p => Avalonia.Threading.Dispatcher.UIThread.Post(() => PostepPobierania = p));
        StanAktualizacji = StanAktualizacji.Pobrana;
        return _pobranyPlik;
    }
}
