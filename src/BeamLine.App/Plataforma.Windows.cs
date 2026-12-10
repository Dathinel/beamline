using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace BeamLine.App;

/// <summary>Lo que cambia entre Windows y Linux (Plataforma.Desktop.cs). Esta es la parte de Windows (WinUI 3).</summary>
internal static partial class Plataforma
{
    public static string Red => "beamline-red.exe";

    public static string Descargas() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    public static void Colocar(Window v, bool fueraDePantalla)
    {
        // AppWindow mide en píxeles físicos: sin la escala, al 200 % la ventana nacería con la mitad de sitio y los botones cortados.
        double escala = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(v)) / 96.0;
        if (escala <= 0) escala = 1;
        Windows.Graphics.RectInt32 pantalla = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(v.AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest).WorkArea;
        int Ancho(int efectivos) => Math.Min((int)(efectivos * escala), pantalla.Width);
        int Alto(int efectivos) => Math.Min((int)(efectivos * escala), pantalla.Height);
        v.AppWindow.Resize(new Windows.Graphics.SizeInt32(Ancho(1040), Alto(700)));
        // 720 de ancho: la columna de equipos (320), los márgenes y los dos botones de elegir; también caben los diálogos (420).
        // shortcut: no se recalcula al pasar la ventana a un monitor con otra escala; hacerlo si alguien se queja.
        if (v.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p)
        {
            p.PreferredMinimumWidth = Ancho(720);
            p.PreferredMinimumHeight = Alto(540);
        }
        if (fueraDePantalla) v.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
    }

    /// <summary>La barra de título es la de la app (logo y nombre) y el icono de la ventana, el de la marca.</summary>
    public static void Barra(Window v, UIElement barra)
    {
        v.ExtendsContentIntoTitleBar = true;
        v.SetTitleBar(barra);
        v.AppWindow.TitleBar.PreferredHeightOption = Microsoft.UI.Windowing.TitleBarHeightOption.Tall;
        string icono = Path.Combine(AppContext.BaseDirectory, "beamline.ico");
        if (File.Exists(icono)) v.AppWindow.SetIcon(icono);
    }

    public static async Task<IReadOnlyList<string>> ElegirArchivosAsync(Window v)
    {
        Microsoft.Windows.Storage.Pickers.FileOpenPicker p = new(v.AppWindow.Id);
        p.FileTypeFilter.Add("*");
        var r = await p.PickMultipleFilesAsync();
        return r is null ? [] : [.. r.Select(x => x.Path)];
    }

    public static async Task<string?> ElegirCarpetaAsync(Window v)
    {
        Microsoft.Windows.Storage.Pickers.FolderPicker p = new(v.AppWindow.Id);
        var r = await p.PickSingleFolderAsync();
        return r?.Path;
    }

    /// <summary>Abre el Explorador con el archivo elegido.</summary>
    public static void Mostrar(string ruta) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{ruta}\"")); // comillas solo en la ruta: explorer separa por comas

    /// <summary>Saca la ventana de minimizada y la pone delante: un diálogo dentro de una ventana minimizada no se ve.</summary>
    public static void TraerAlFrente(Window v)
    {
        // Solo si está minimizada: Restore() le quitaría el maximizado a una que ya se ve.
        if (v.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } p) p.Restore();
        v.Activate();
    }

    /// <summary>Hace parpadear el botón de la barra de tareas hasta que la ventana vuelva al frente (sin robarle el foco a nadie).</summary>
    public static void Parpadear(Window v)
    {
        nint ventana = WinRT.Interop.WindowNative.GetWindowHandle(v);
        if (ventana == 0 || GetForegroundWindow() == ventana) return;
        Flashwinfo f = new() { Tamano = (uint)Marshal.SizeOf<Flashwinfo>(), Ventana = ventana, Banderas = FlashwAll | FlashwTimernofg };
        FlashWindowEx(ref f);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Flashwinfo
    {
        public uint Tamano;
        public nint Ventana;
        public uint Banderas;
        public uint Veces;
        public uint Ritmo;
    }

    private const uint FlashwAll = 3, FlashwTimernofg = 12;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlashWindowEx(ref Flashwinfo info);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint ventana);
}
