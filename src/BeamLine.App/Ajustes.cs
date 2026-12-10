using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeamLine.App;

/// <summary>Un equipo guardado: se le envía por clave (o billete si lo hay) y, si es de confianza, lo suyo se guarda sin preguntar.</summary>
internal sealed class Guardado
{
    public string Alias { get; set; } = "";
    public string Clave { get; set; } = "";
    public string? Billete { get; set; }
    public bool Confianza { get; set; }
}

internal sealed class Ajustes
{
    public string Alias { get; set; } = Environment.MachineName;
    public string Carpeta { get; set; } = Path.Combine(Plataforma.Descargas(), "BeamLine");
    /// <summary>«n0» (internet con el relé público), «ninguno» (solo directa) o una URL https de relé propio.</summary>
    public string Rele { get; set; } = "n0";
    /// <summary>Con relé propio: que todo vaya por él (oculta la IP a los demás).</summary>
    public bool SoloRele { get; set; }
    /// <summary>MiB por segundo que sirve como mucho este equipo; 0, sin límite.</summary>
    public double LimiteSubidaMBs { get; set; }
    public List<Guardado> Equipos { get; set; } = [];

    public static Ajustes Cargar(string archivo)
    {
        Ajustes a = new();
        try
        {
            if (File.Exists(archivo))
                a = JsonSerializer.Deserialize(File.ReadAllText(archivo), AjustesJson.Default.Ajustes) ?? a;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Dañado o ilegible: se empieza de cero sin pisarlo hasta el próximo guardado.
        }
        // Un null escrito a mano o por otra versión no debe impedir arrancar.
        Ajustes def = new();
        if (string.IsNullOrWhiteSpace(a.Alias)) a.Alias = def.Alias;
        if (string.IsNullOrWhiteSpace(a.Carpeta)) a.Carpeta = def.Carpeta;
        if (string.IsNullOrWhiteSpace(a.Rele)) a.Rele = def.Rele;
        a.Equipos = [.. (a.Equipos ?? []).Where(g => !string.IsNullOrEmpty(g?.Clave))];
        foreach (Guardado g in a.Equipos) g.Alias ??= "";
        return a;
    }

    public void Guardar(string archivo)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(archivo)!);
        string tmp = archivo + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, AjustesJson.Default.Ajustes));
        File.Move(tmp, archivo, true);
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Ajustes))]
internal sealed partial class AjustesJson : JsonSerializerContext;
