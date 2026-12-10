using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BeamLine.App;

public partial class App : Application
{
    // El desinstalador (BeamLine.iss) mira este nombre para no borrar con la app abierta.
    private static readonly Mutex? Abierta = OperatingSystem.IsWindows() ? new(false, "BeamLine-4E2B6C1D") : null;
    private static Mutex? _unica; // estático: el nombre queda tomado mientras viva el proceso
    private MainWindow? _ventana;

    public App()
    {
        InitializeComponent();
        // Sin esto, una excepción en cualquier manejador cierra la app y corta las transferencias en curso.
        UnhandledException += (_, e) =>
        {
            if (_ventana is null) return; // fallo de arranque: que el proceso caiga y suelte los mutex, no que quede vivo sin ventana
            e.Handled = true;
            Debug.WriteLine(e.Exception);
            _ventana?.Avisar("Eso no se pudo hacer. Si se repite, cierra y vuelve a abrir BeamLine.", InfoBarSeverity.Error);
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Arranque a = Arranque.Leer(Environment.GetCommandLineArgs());
        if (YaAbierta(a.Datos)) Environment.Exit(0);
        MainWindow v = new(a);
        v.Activate();
        _ventana = v; // solo con la ventana a la vista se tragan las excepciones
    }

    /// <summary>
    /// Una instancia por carpeta de datos: dos compartirían identidad, almacén y ajustes.json, y la última en guardar pisaría a la otra.
    /// shortcut: la segunda sale sin traer al frente la ventana ya abierta; mejorarlo si alguien cree que la app no arranca.
    /// </summary>
    private static bool YaAbierta(string datos)
    {
        string ruta = Path.GetFullPath(datos);
        if (OperatingSystem.IsWindows()) ruta = ruta.ToUpperInvariant(); // en Windows «--perfil Ana» y «--perfil ana» son la misma carpeta
        try
        {
            // La huella de la ruta: un nombre de mutex no admite barras.
            _unica = new Mutex(true, "BeamLine-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ruta))), out bool primera);
            return !primera;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or UnauthorizedAccessException or IOException)
        {
            return false; // sin mutex con nombre en este sistema se abre sin guarda, como antes
        }
    }
}
