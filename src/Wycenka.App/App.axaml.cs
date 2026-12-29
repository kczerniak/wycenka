using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Wycenka.App.Services;
using Wycenka.App.ViewModels;
using Wycenka.App.Views;

namespace Wycenka.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainViewModel();
            vm.Aktualizator = AktualizatorGitHub.Utworz(MainViewModel.Wersja);
            desktop.MainWindow = new MainWindow { DataContext = vm };
            desktop.MainWindow.Closed += (_, _) => vm.PoZamknieciu();

            // Plik .wycenka przekazany z linii poleceń (np. „Otwórz za pomocą…”).
            var plik = desktop.Args?.FirstOrDefault(File.Exists);
            if (plik is not null) _ = vm.OtworzPlikAsync(plik);

            if (InstalatorAktualizacji.OdbierzNieudana() is { } nieudana)
                desktop.MainWindow.Opened += async (_, _) =>
                {
                    await Task.Delay(500);   // okno musi się najpierw zmaksymalizować
                    await vm.PokazNieudanaAsync(nieudana);
                };

            _ = vm.AktualizujWTleAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
