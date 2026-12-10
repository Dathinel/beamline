using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace BeamLine.App;

public abstract partial class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Poner<T>(ref T campo, T valor, [CallerMemberName] string? nombre = null)
    {
        if (EqualityComparer<T>.Default.Equals(campo, valor)) return;
        campo = valor;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nombre));
    }

    protected void Avisar(string nombre) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nombre));
}

/// <summary>A quién se puede enviar: un equipo cercano (mDNS), uno guardado o los dos.</summary>
public sealed partial class Destino(string clave) : Observable
{
    private string _alias = "";
    private bool _cercano;
    private bool _guardado;
    private bool _confianza;

    public string Clave { get; } = clave;
    public string? Billete { get; set; }
    public string Alias { get => _alias; set { Poner(ref _alias, value); Avisar(nameof(Iniciales)); } }
    public bool Cercano { get => _cercano; set { Poner(ref _cercano, value); Avisar(nameof(Detalle)); Avisar(nameof(Icono)); } }
    public bool Guardado { get => _guardado; set { Poner(ref _guardado, value); Avisar(nameof(Detalle)); Avisar(nameof(TextoGuardar)); } }
    public bool Confianza { get => _confianza; set { Poner(ref _confianza, value); Avisar(nameof(Detalle)); } }

    /// <summary>Lo que se pasa a «ofrecer»: el billete lleva direcciones; la clave sola se busca por mDNS o por internet.</summary>
    public string A => Billete ?? Clave;

    public string Detalle
    {
        get
        {
            // La huella antes que «guarda sin preguntar»: es lo que se comprueba de viva voz y no debe cortarse.
            string huella = Texto.Huella(Clave);
            string texto = Cercano ? "En tu red" : Guardado ? "Guardado" : "";
            if (huella.Length > 0) texto += $" · {huella}";
            return Confianza ? texto + " · guarda sin preguntar" : texto;
        }
    }

    public string TextoGuardar => Guardado ? "Quitar de la lista" : "Guardar en la lista";

    public string Iniciales => Texto.Iniciales(_alias);

    /// <summary>Wifi si está en tu red; estrella si solo está guardado.</summary>
    public string Icono => Cercano ? "" : "";

    /// <summary>Lo que lee el lector de pantalla al llegar a la fila.</summary>
    public override string ToString() => $"{Alias}, {Detalle}";
}

/// <summary>Un envío o una recepción, con su avance.</summary>
public sealed partial class Transferencia(long id, bool entrante, string titulo, long total) : Observable
{
    private double _progreso;
    private string _estado = "";
    private bool _activa = true;
    private bool _fallo;
    private bool _ok;
    private string? _mostrar;

    public long Id { get; } = id;
    public bool Entrante { get; } = entrante;
    public string Titulo { get; } = titulo;
    /// <summary>Flecha mientras va; marca o equis al terminar.</summary>
    public string Icono => _ok ? "" : _fallo ? "" : Entrante ? "" : "";
    public long Total { get; set; } = total;
    public double Progreso { get => _progreso; set => Poner(ref _progreso, value); }
    public string Estado { get => _estado; set => Poner(ref _estado, value); }
    public bool Activa { get => _activa; set => Poner(ref _activa, value); }
    public bool Fallo { get => _fallo; set { Poner(ref _fallo, value); Avisar(nameof(Icono)); } }
    public bool Ok { get => _ok; set { Poner(ref _ok, value); Avisar(nameof(Icono)); } }
    public int Archivos { get; set; }
    public int Aceptados { get; set; }
    /// <summary>Dónde se guarda lo recibido (la carpeta de Ajustes al aceptar).</summary>
    public string? Carpeta { get; set; }
    /// <summary>En qué apertura de la red nació: su id solo vale dentro de ella.</summary>
    internal int Red { get; set; }
    internal long BytesAntes { get; set; }
    internal DateTime CuandoAntes { get; set; }
    internal double Ritmo { get; set; }

    /// <summary>Lo que abre «Mostrar» en el Explorador al terminar de recibir.</summary>
    public string? Mostrar { get => _mostrar; set { Poner(ref _mostrar, value); Avisar(nameof(PuedeMostrar)); } }
    public bool PuedeMostrar => _mostrar is not null;

    /// <summary>Lo que lee el lector de pantalla al llegar a la fila.</summary>
    public override string ToString() => $"{Titulo}. {Estado}";
}

internal static class Texto
{
    public static string Tamano(long b) => b switch
    {
        < 1024 => $"{b} B",
        < 1L << 20 => $"{Num(b / 1024.0, "0.#")} KB",
        < 1L << 30 => $"{Num(b / (double)(1L << 20), "0.#")} MB",
        _ => $"{Num(b / (double)(1L << 30), "0.##")} GB",
    };

    // La app compila sin culturas (InvariantGlobalization): la coma decimal se pone a mano.
    private static string Num(double v, string formato) =>
        v.ToString(formato, System.Globalization.CultureInfo.InvariantCulture).Replace('.', ',');

    /// <summary>La carpeta escrita en Ajustes tal como hay que guardarla (sin las comillas de «Copiar como ruta de acceso»), o null si no es una ruta completa.</summary>
    public static string? Carpeta(string escrita)
    {
        string r = escrita.Trim().Trim('"').Trim();
        return Path.IsPathFullyQualified(r) ? r : null;
    }

    /// <summary>Las cuatro palabras de la clave (Sala), para comparar de viva voz que el equipo es quien dice.</summary>
    public static string Huella(string clave)
    {
        try { return Dathinel.Sala.Huella.Palabras(clave); }
        catch (Exception ex) when (ex is FormatException or ArgumentException) { return ""; }
    }

    public static string Duracion(double segundos) => segundos switch
    {
        < 60 => $"{Math.Max(1, (int)segundos)} s",
        < 3600 => $"{(int)(segundos / 60)} min",
        _ => $"{(int)(segundos / 3600)} h {(int)(segundos % 3600 / 60)} min",
    };

    public static string Iniciales(string alias)
    {
        string[] p = alias.Split([' ', '-', '_', '('], StringSplitOptions.RemoveEmptyEntries);
        return p.Length switch
        {
            0 => "?",
            1 => p[0][..Math.Min(2, p[0].Length)].ToUpperInvariant(),
            _ => $"{char.ToUpperInvariant(p[0][0])}{char.ToUpperInvariant(p[1][0])}",
        };
    }

    public static string Archivos(int n) => n == 1 ? "1 archivo" : $"{n} archivos";

    public static string Error(string? codigo) => codigo switch
    {
        "rechazado" => "Lo rechazó",
        "cancelado" => "Cancelado",
        "sin-conexion" => "No se pudo conectar con el otro equipo",
        "red" => "Se cortó la conexión; si se vuelve a enviar, sigue donde iba",
        "huella" => "Un archivo cambió mientras se enviaba",
        "disco" => "No se pudo escribir en el disco",
        "ocupado" => "El otro equipo tiene demasiadas ofertas pendientes",
        "ritmo" => "Son demasiados envíos seguidos a ese equipo. Espera un minuto y vuelve a enviarlo",
        "version" => "El otro equipo usa una versión de BeamLine que no es compatible",
        "cerrado" => "Se cerró BeamLine",
        "sin-directa" => "No se pudo conectar directo con el otro equipo, y por el relé público no se envían archivos. Usad la misma red o un relé propio (Ajustes)",
        "demasiado-grande" => "Son demasiados archivos o rutas demasiado largas para un solo envío. Envíalos en varias veces o comprímelos",
        null or "" => "Falló",
        _ => $"Falló ({codigo})",
    };
}
