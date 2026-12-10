using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using BeamLine.Nucleo;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace BeamLine.App;

#pragma warning disable CA1001 // _turnoRed vive lo que la ventana, y la ventana lo que el proceso
public sealed partial class MainWindow : Window
#pragma warning restore CA1001
{
    private const int MaxArchivos = 4096; // docs/protocolo.md §4
    private const int MaxSinFila = 256;

    private readonly Arranque _arranque;
    private readonly string _archivoAjustes;
    private readonly Ajustes _ajustes;
    private readonly string _identidad;
    private readonly DispatcherQueue _hilo;
    private readonly DispatcherQueueTimer _reloj;
    private readonly Queue<Oferta> _pendientes = new();
    // Eventos de un id cuya fila aún no existe (el envío vuelve de «ofrecer» después de que llegue su respuesta).
    private readonly Dictionary<long, List<object>> _sinFila = [];
    private Beam? _beam;
    // Cerrar y abrir la red, de uno en uno: dos aperturas a la vez compartirían identidad y almacén.
    private readonly SemaphoreSlim _turnoRed = new(1, 1);
    private int _red; // cuántas veces se ha abierto la red: los ids de beamline-red empiezan de nuevo en cada una
    private bool _eligiendo;
    // Con qué se abrió la red en marcha: los ajustes pueden haber cambiado sin reabrirla.
    private (string Rele, bool SoloRele) _redAbierta = ("n0", false);
    private ContentDialog? _dialogo;
    private bool _hayDialogo;
    private bool _cierreConfirmado;
    private long _ofertaEnDialogo = -1;

    public ObservableCollection<Destino> Destinos { get; } = [];
    public ObservableCollection<Transferencia> Transferencias { get; } = [];

    internal MainWindow(Arranque arranque)
    {
        _arranque = arranque;
        _hilo = DispatcherQueue.GetForCurrentThread();
        InitializeComponent();
        Plataforma.Colocar(this, arranque.Autoprueba is not null);
        Plataforma.Barra(this, BarraTitulo);
        Title = TextoTitulo.Text = arranque.Perfil is null ? "BeamLine" : $"BeamLine ({arranque.Perfil})";
        Transferencias.CollectionChanged += (_, _) =>
            SinTransferencias.Visibility = Transferencias.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        _archivoAjustes = Path.Combine(arranque.Datos, "ajustes.json");
        _ajustes = Ajustes.Cargar(_archivoAjustes);
        if (arranque.Perfil is not null && !File.Exists(_archivoAjustes)) _ajustes.Alias = $"{Environment.MachineName} ({arranque.Perfil})";
        if (_ajustes.NoLeido)
        {
            // Sin saber si tenía «todo por mi relé», no se sale por el relé público: mejor solo la red local que mostrar la IP.
            _ajustes.Rele = "ninguno";
            Avisar("No se pudieron leer tus ajustes (el archivo está dañado o lo usa otro programa). Por ahora solo se conecta a tu red local y sin tus equipos guardados. Revísalos en Ajustes; el archivo anterior se guardará como ajustes.json.bak.", InfoBarSeverity.Warning);
        }
        if (arranque.Autoprueba is not null)
        {
            _ajustes.Rele = "ninguno";
            _ajustes.Carpeta = Path.Combine(arranque.Datos, "recibido");
        }
        _identidad = Dathinel.Sala.Identidad.CargarOCrear(Path.Combine(arranque.Datos, "identidad.key"));
        foreach (Guardado g in _ajustes.Equipos)
        {
            // Los guardados por billete antes del 23-nov llevaban el billete como clave.
            string clave = g.Clave.StartsWith("beam1", StringComparison.Ordinal) ? Beam.ClaveDeBillete(g.Clave) ?? g.Clave : g.Clave;
            if (Destinos.Any(d => d.Clave == clave)) continue;
            Destinos.Add(new Destino(clave) { Alias = g.Alias, Billete = g.Billete, Guardado = true, Confianza = g.Confianza });
        }

        _reloj = _hilo.CreateTimer();
        _reloj.Interval = TimeSpan.FromSeconds(5);
        _reloj.Tick += async (_, _) => { MarcarAtascadas(Transferencias, DateTime.UtcNow); await RefrescarEstadoAsync(); };
        Closed += (_, _) => CerrarAsync().AsTask().Wait(TimeSpan.FromSeconds(3)); // beamline-red muere solo si muere la app
        if (arranque.Autoprueba is null) AppWindow.Closing += (_, a) => a.Cancel = AlIntentarCerrar();
        ActualizarZona();
        _ = IniciarAsync();
    }

    private async Task IniciarAsync()
    {
        await _turnoRed.WaitAsync();
        try { await AbrirBeamAsync(); }
        finally { _turnoRed.Release(); }
        if (_arranque.Autoprueba is not null) await Autoprueba.CorrerAsync(this, _arranque);
    }

    // ---------- Red ----------

    /// <summary>Siempre con <see cref="_turnoRed"/> tomado.</summary>
    private async Task AbrirBeamAsync()
    {
        _red++;
        MiAlias.Text = _ajustes.Alias;
        MisIniciales.Text = Texto.Iniciales(_ajustes.Alias);
        Estado("Conectando…", Amarillo);
        bool autoprueba = _arranque.Autoprueba is not null;
        (string Rele, bool SoloRele) abierta = (_ajustes.Rele, _ajustes.SoloRele && EsUrl(_ajustes.Rele));
        try
        {
            Beam b = await Beam.AbrirAsync(Path.Combine(AppContext.BaseDirectory, Plataforma.Red),
                new OpcionesEquipo(_identidad, _ajustes.Alias, Path.Combine(_arranque.Datos, "almacen"),
                    new OpcionesRed(abierta.Rele, abierta.SoloRele, Mdns: !autoprueba,
                        LimiteSubida: _ajustes.LimiteSubidaMBs > 0 ? (long)(_ajustes.LimiteSubidaMBs * (1 << 20)) : null)), b =>
                {
                    // Cada evento se aplica solo si su red sigue siendo la actual (tras reabrir desde Ajustes, los ids empiezan de nuevo).
                    void En(Action a) => _hilo.TryEnqueue(() => { if (ReferenceEquals(_beam, b)) a(); });
                    b.OfertaRecibida += o => En(() => AlRecibirOferta(o));
                    b.OfertaRetirada += id => En(() => AlRetirarOferta(id));
                    b.Respondida += r => En(() => AlEvento(r.Envio, r));
                    b.Avanzo += a => En(() => AlEvento(a.Id, a));
                    b.Termino += f => En(() => AlEvento(f.Id, f));
                    b.CercanoCambio += c => En(() => AlCambiarCercano(c));
                    b.Caido += _ => En(() => AlCaer(b));
                    b.ManejadorFallo += e => Debug.WriteLine(e);
                });
            _beam = b;
            _redAbierta = abierta;
            _reloj.Start();
            await RefrescarEstadoAsync();
        }
        catch (BeamException e)
        {
            Estado("Sin red", Rojo);
            Avisar($"No se pudo abrir la red: {e.Message.TrimEnd('.')}. Cierra y vuelve a abrir BeamLine.", InfoBarSeverity.Error);
        }
        ActualizarZona();
    }

    private async Task RefrescarEstadoAsync()
    {
        if (_beam is not { } b) return;
        try
        {
            Estado e = await b.EstadoAsync();
            if (!ReferenceEquals(_beam, b)) return;
            // Por si se perdió algún evento «cercano»: la lista del estado manda.
            foreach (Cercano c in e.Cercanos)
                if (Destinos.FirstOrDefault(d => d.Clave == c.Clave) is not { Cercano: true } d || d.Alias != c.Alias) AlCambiarCercano(c);
            foreach (Destino d in Destinos.Where(d => d.Cercano && e.Cercanos.All(c => c.Clave != d.Clave)).ToList())
                AlCambiarCercano(new Cercano(d.Clave, d.Alias, false));
            if (_redAbierta.Rele == "ninguno") Estado("Sin relé: tu red y tickets con dirección directa", Verde);
            else if (!e.ReleConectado) Estado("Solo tu red (sin conexión con el relé)", Amarillo);
            else Estado(EsUrl(_redAbierta.Rele) ? (_redAbierta.SoloRele ? "Conectado por tu relé (tu IP queda oculta)" : "Tu red e internet, con tu relé")
                : "Conectado: tu red e internet", Verde);
        }
        catch (BeamException)
        {
            // Caido ya lo avisa.
        }
    }

    // Los pinceles de tema de WinUI no se encuentran desde Application.Resources: colores fijos que se leen en claro y oscuro.
    private static readonly SolidColorBrush Verde = new(Windows.UI.Color.FromArgb(255, 0x22, 0xC5, 0x5E));
    private static readonly SolidColorBrush Amarillo = new(Windows.UI.Color.FromArgb(255, 0xEA, 0xB3, 0x08));
    private static readonly SolidColorBrush Rojo = new(Windows.UI.Color.FromArgb(255, 0xEF, 0x44, 0x44));
    private static readonly SolidColorBrush Acento = new(Windows.UI.Color.FromArgb(255, 0x0E, 0xA5, 0xE9));
    private Brush? _bordeZona;

    private void Estado(string texto, SolidColorBrush color)
    {
        MiEstado.Text = texto;
        MiPunto.Fill = color;
    }

    private static bool EsUrl(string rele) => rele.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private async ValueTask CerrarAsync()
    {
        _reloj.Stop();
        Beam? b = Interlocked.Exchange(ref _beam, null);
        if (b is not null) await b.DisposeAsync().ConfigureAwait(false); // sin volver al hilo de la interfaz: Closed espera bloqueándolo
    }

    /// <summary>beamline-red murió: nada de lo que había en curso va a terminar, y la ventana tiene que decirlo.</summary>
    private void AlCaer(Beam b)
    {
        _reloj.Stop();
        _beam = null;
        _ = b.DisposeAsync().AsTask(); // suelta el proceso; CerrarAsync ya no lo verá
        _sinFila.Clear();
        _pendientes.Clear();
        if (_dialogo is not null) { _ofertaEnDialogo = -1; _dialogo.Hide(); } // como una oferta retirada: no hay a quién responder
        foreach (Transferencia t in Transferencias.Where(t => t.Activa))
        {
            t.Activa = false;
            t.Fallo = true;
            t.Progreso = 100;
            t.Estado = "Se detuvo la red; si se vuelve a enviar, sigue donde iba";
        }
        foreach (Destino d in Destinos.Where(d => d.Cercano).ToList()) AlCambiarCercano(new Cercano(d.Clave, d.Alias, false));
        Estado("La red se detuvo", Rojo);
        Avisar("La red se detuvo. Cierra y vuelve a abrir BeamLine.", InfoBarSeverity.Error);
        ActualizarZona();
    }

    /// <summary>Devuelve true si el cierre de la ventana debe cancelarse.</summary>
    private bool AlIntentarCerrar()
    {
        if (_cierreConfirmado) return false;
        if (!Transferencias.Any(t => t.Activa) && _pendientes.Count == 0 && _ofertaEnDialogo == -1) return false;
        Plataforma.TraerAlFrente(this); // cerrada desde la barra de tareas estando minimizada, la pregunta no se vería
        if (_hayDialogo) // solo cabe un ContentDialog a la vez
        {
            Avisar("No se cerró BeamLine: hay envíos o recepciones sin terminar. Responde primero al diálogo abierto.", InfoBarSeverity.Warning);
            return true;
        }
        _ = ConfirmarCierreAsync();
        return true;
    }

    private async Task ConfirmarCierreAsync()
    {
        _hayDialogo = true;
        ContentDialogResult r;
        try
        {
            r = await new ContentDialog
            {
                XamlRoot = Raiz.XamlRoot,
                Title = "Hay transferencias en curso",
                Content = "Si cierras BeamLine se cortan. Lo recibido a medias se reanuda si te lo vuelven a enviar.",
                PrimaryButtonText = "Cerrar y cortarlas",
                CloseButtonText = "No cerrar",
                DefaultButton = ContentDialogButton.Close,
            }.ShowAsync();
        }
        finally
        {
            _hayDialogo = false;
        }
        if (r == ContentDialogResult.Primary)
        {
            _cierreConfirmado = true;
            Close();
        }
        else if (_pendientes.Count > 0)
        {
            _ = MostrarOfertasAsync(); // ofertas llegadas con la pregunta abierta
        }
    }

    // ---------- Equipos ----------

    private void AlCambiarCercano(Cercano c)
    {
        Destino? d = Destinos.FirstOrDefault(x => x.Clave == c.Clave);
        if (c.Visto)
        {
            if (d is null) Destinos.Insert(0, d = new Destino(c.Clave));
            d.Alias = c.Alias;
            d.Cercano = true;
        }
        else if (d is not null)
        {
            d.Cercano = false;
            if (!d.Guardado) Destinos.Remove(d);
        }
        ActualizarZona();
    }

    private List<Destino> Elegidos => [.. ListaDestinos.SelectedItems.OfType<Destino>()];

    private void ListaDestinos_SelectionChanged(object sender, SelectionChangedEventArgs e) => ActualizarZona();

    private void ActualizarZona()
    {
        SinEquipos.Visibility = Destinos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool sinRed = _beam is null; // conectando, o la red no abrió o se detuvo: la cabecera dice cuál
        TextoSinEquipos.Text = sinRed ? "Sin conexión: ahora no se buscan equipos."
            : _redAbierta.SoloRele ? "Con todo por tu relé no se buscan equipos en tu red. Pega un ticket abajo."
            : "Buscando equipos… Los de tu red aparecen solos al abrir BeamLine en ellos. Para uno de fuera, pega su ticket abajo.";
        List<Destino> e = Elegidos;
        string? a = e.Count switch
        {
            0 => Beam.ClaveDeBillete(CajaBillete.Text) is not null ? "quien te dio el ticket" : null,
            1 => e[0].Alias,
            _ => $"{e.Count} equipos a la vez",
        };
        TextoZona.Text = sinRed ? "Sin conexión" : a is null ? "Elige a quién enviar" : "Suelta aquí archivos o carpetas";
        DetalleZona.Text = sinRed ? "Se podrá enviar cuando conecte"
            : a is not null ? $"Se enviarán a {a}"
            : e.Count == 0 && !string.IsNullOrWhiteSpace(CajaBillete.Text) ? "Ese ticket no vale: cópialo entero, empieza por beam1"
            : "Marca un equipo de la lista o pega un ticket";
        ElegirArchivos.IsEnabled = ElegirCarpeta.IsEnabled = a is not null && !sinRed && !_eligiendo;
    }

    private void CajaBillete_TextChanged(object sender, TextChangedEventArgs e)
    {
        GuardarBillete.IsEnabled = Beam.ClaveDeBillete(CajaBillete.Text) is not null;
        if (GuardarBillete.IsEnabled) ListaDestinos.SelectedItems.Clear();
        ActualizarZona();
    }

    private void GuardarBillete_Click(object sender, RoutedEventArgs e)
    {
        string billete = CajaBillete.Text.Trim();
        if (Beam.ClaveDeBillete(billete) is not { } clave) return;
        if (clave == _beam?.Clave)
        {
            Avisar("Ese es el ticket de este equipo.", InfoBarSeverity.Informational);
            return;
        }
        Destino? d = Destinos.FirstOrDefault(x => x.Clave == clave);
        if (d is null) Destinos.Add(d = new Destino(clave) { Alias = $"Equipo {Destinos.Count(x => x.Guardado) + 1}" });
        d.Billete = billete;
        d.Guardado = true;
        CajaBillete.Text = "";
        ListaDestinos.SelectedItems.Clear();
        ListaDestinos.SelectedItems.Add(d);
        GuardarEquipos();
    }

#pragma warning disable CA1822 // lo engancha el XAML: tiene que ser de instancia
    private void ListaDestinos_ContextRequested(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs args)
#pragma warning restore CA1822
    {
        // Con teclado (Mayús+F10) el evento nace en el ListViewItem y no pasa por el Grid de la plantilla, que es quien tiene el menú.
        if (args.OriginalSource is not ListViewItem { ContentTemplateRoot: FrameworkElement { ContextFlyout: { } menu } } item) return;
        menu.ShowAt(item);
        args.Handled = true;
    }

    private void Guardar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Destino d) return;
        d.Guardado = !d.Guardado;
        if (!d.Guardado)
        {
            d.Confianza = false;
            if (!d.Cercano) Destinos.Remove(d);
        }
        GuardarEquipos();
        ActualizarZona();
    }

    private void Confianza_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Destino d) return;
        d.Confianza = !d.Confianza;
        if (d.Confianza) d.Guardado = true;
        GuardarEquipos();
    }

    private bool GuardarEquipos()
    {
        _ajustes.Equipos = [.. Destinos.Where(d => d.Guardado).Select(d => new Guardado { Alias = d.Alias, Clave = d.Clave, Billete = d.Billete, Confianza = d.Confianza })];
        try { _ajustes.Guardar(_archivoAjustes); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Avisar("No se pudieron guardar los ajustes: " + ex.Message, InfoBarSeverity.Warning); return false; }
    }

    private void CopiarBillete_Click(object sender, RoutedEventArgs e)
    {
        if (_beam is null)
        {
            // Sin _beam y con el turno libre, la red no abrió o se detuvo: esperar no sirve.
            if (_turnoRed.CurrentCount == 0) Avisar("Todavía no hay conexión: el ticket se puede copiar cuando termine de conectar.", InfoBarSeverity.Informational);
            else Avisar("No hay conexión. Cierra y vuelve a abrir BeamLine.", InfoBarSeverity.Error);
            return;
        }
        try
        {
            DataPackage p = new();
            p.SetText(_beam.Billete);
            Clipboard.SetContent(p);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            Avisar("No se pudo copiar: otro programa está usando el portapapeles. Inténtalo otra vez.", InfoBarSeverity.Warning);
            return;
        }
        Avisar("Ticket copiado. Quien lo tenga puede ofrecerte archivos; tú decides si los aceptas.", InfoBarSeverity.Success);
    }

    // ---------- Enviar ----------

    private void Zona_DragOver(object sender, DragEventArgs e)
    {
        if (_beam is not null && e.DataView.Contains(StandardDataFormats.StorageItems) && Objetivo() is not null)
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Enviar";
            Resaltar(true);
        }
    }

    private void Zona_DragLeave(object sender, DragEventArgs e) => Resaltar(false);

    private void Resaltar(bool si)
    {
        _bordeZona ??= BordeZona.Stroke;
        BordeZona.Stroke = si ? Acento : _bordeZona;
    }

    private async void Zona_Drop(object sender, DragEventArgs e)
    {
        Resaltar(false);
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        // Lo arrastrado desde un zip, un móvil o el correo no tiene ruta en el disco (o ni se deja leer).
        List<string> rutas = [];
        try
        {
            IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            rutas = [.. items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p))];
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
        }
        if (rutas.Count == 0)
        {
            Avisar("Eso no se puede enviar desde ahí: cópialo antes a una carpeta.", InfoBarSeverity.Warning);
            return;
        }
        await EnviarRutasAsync(rutas);
    }

    private async void ElegirArchivos_Click(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<string> r = await Elegir(() => Plataforma.ElegirArchivosAsync(this), []);
        r = [.. r.Where(p => !string.IsNullOrEmpty(p))]; // el selector puede devolver elementos sin ruta en el disco
        if (r.Count > 0) await EnviarRutasAsync(r);
    }

    private async void ElegirCarpeta_Click(object sender, RoutedEventArgs e)
    {
        if (await Elegir(() => Plataforma.ElegirCarpetaAsync(this), null) is { } r) await EnviarRutasAsync([r]);
    }

    /// <summary>Un selector cada vez (en Linux no son modales) y, si no hay ninguno que abrir, se dice.</summary>
    private async Task<T> Elegir<T>(Func<Task<T>> abrir, T nada)
    {
        _eligiendo = true; // ActualizarZona corre sola (un equipo que aparece) y no debe volver a encender los botones
        ElegirArchivos.IsEnabled = ElegirCarpeta.IsEnabled = false;
        try
        {
            return await abrir();
        }
        catch (InvalidOperationException ex)
        {
            Avisar(ex.Message, InfoBarSeverity.Warning);
            return nada;
        }
        catch (COMException)
        {
            Avisar("No se pudo abrir el selector. Arrastra los archivos a la ventana.", InfoBarSeverity.Warning);
            return nada;
        }
        finally
        {
            _eligiendo = false;
            ActualizarZona();
        }
    }

    private List<(string A, string Alias)>? Objetivo()
    {
        List<Destino> e = Elegidos;
        if (e.Count > 0) return [.. e.Select(d => (d.A, d.Alias))];
        string t = CajaBillete.Text.Trim();
        return Beam.ClaveDeBillete(t) is not null ? [(t, "quien te dio el ticket")] : null;
    }

    internal async Task<IReadOnlyList<long>> EnviarRutasAsync(IReadOnlyList<string> rutas)
    {
        if (_beam is not { } beam || rutas.Count == 0) return [];
        if (Objetivo() is not { Count: > 0 } destinos)
        {
            Avisar("Elige primero a quién enviar.", InfoBarSeverity.Informational);
            return [];
        }
        if (destinos.Count > 8)
        {
            Avisar("Se puede enviar a 8 equipos a la vez como mucho.", InfoBarSeverity.Informational);
            return [];
        }
        // Recorrer carpetas y leer tamaños puede tardar (disco lento, miles de archivos): fuera del hilo de la interfaz.
        Task<(List<ArchivoAEnviar> Lista, long Total, string? Error)> reunir = Task.Run(() => Reunir(rutas));
        const string preparando = "Preparando los archivos…";
        // Solo si tarda: en un envío corriente el aviso parpadearía.
        if (await Task.WhenAny(reunir, Task.Delay(500)) != reunir) Avisar(preparando, InfoBarSeverity.Informational);
        (List<ArchivoAEnviar> Lista, long Total, string? Error) r = await reunir;
        if (Aviso.Message == preparando) Aviso.IsOpen = false;
        if (r.Error is not null)
        {
            Avisar(r.Error, InfoBarSeverity.Warning);
            return [];
        }
        if (!ReferenceEquals(_beam, beam))
        {
            Avisar("La conexión cambió mientras se preparaban los archivos; vuelve a enviarlos.", InfoBarSeverity.Informational);
            return [];
        }
        try
        {
            IReadOnlyList<long> ids = destinos.Count == 1
                ? [await beam.OfrecerAsync(destinos[0].A, r.Lista)]
                : await beam.OfrecerVariosAsync([.. destinos.Select(d => d.A)], r.Lista);
            for (int i = 0; i < ids.Count; i++)
            {
                Insertar(new Transferencia(ids[i], false, $"Para {destinos[i].Alias}: {Texto.Archivos(r.Lista.Count)}, {Texto.Tamano(r.Total)}", r.Total)
                {
                    Estado = "Esperando a que lo acepte…",
                    Archivos = r.Lista.Count,
                    Aceptados = r.Lista.Count,
                });
            }
            return ids;
        }
        catch (BeamException ex)
        {
            Avisar("No se pudo enviar: " + ex.Message, InfoBarSeverity.Error);
            return [];
        }
    }

    internal static (List<ArchivoAEnviar> Lista, long Total, string? Error) Reunir(IReadOnlyList<string> rutas)
    {
        List<ArchivoAEnviar> lista = [];
        long total = 0;
        try
        {
            foreach (string r in rutas)
            {
                if (Directory.Exists(r)) lista.AddRange(Beam.DeCarpeta(r, MaxArchivos + 1 - lista.Count));
                else lista.Add(new ArchivoAEnviar(r, Path.GetFileName(r)));
                if (lista.Count > MaxArchivos)
                    return (lista, 0, $"Son más de {MaxArchivos} archivos. Comprímelos o envíalos en varias veces.");
            }
            // beamline-red rechazaría la oferta entera sin decir cuál sobra (compara sin distinguir mayúsculas).
            HashSet<string> vistos = new(StringComparer.OrdinalIgnoreCase);
            foreach (ArchivoAEnviar x in lista)
                if (!vistos.Add(x.Nombre))
                    return (lista, 0, $"Hay dos archivos llamados «{x.Nombre}». Envíalos por separado o dentro de su carpeta.");
            foreach (ArchivoAEnviar x in lista) total += new FileInfo(x.Ruta).Length;
        }
        catch (ArgumentException ex)
        {
            return (lista, 0, ex.Message); // el texto es de BeamLine (una unidad entera no se envía)
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (lista, 0, "No se pudo leer lo elegido: " + ex.Message);
        }
        return lista.Count == 0 ? (lista, 0, "No hay archivos que enviar (las carpetas vacías no se envían).") : (lista, total, null);
    }

    // ---------- Recibir ----------

    private void AlRecibirOferta(Oferta o)
    {
        Destino? d = Destinos.FirstOrDefault(x => x.Clave == o.De);
        if (d is { Confianza: true })
        {
            _ = AceptarAsync(o, [.. Enumerable.Range(0, o.Archivos.Count)], "Guardado sin preguntar");
            return;
        }
        _pendientes.Enqueue(o);
        Plataforma.Parpadear(this);
        if (!_hayDialogo) _ = MostrarOfertasAsync();
    }

    private async Task MostrarOfertasAsync()
    {
        _hayDialogo = true;
        try
        {
            while (_pendientes.TryDequeue(out Oferta? o))
            {
                ListView archivos = new() { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 260 };
                // El tamaño delante: un nombre largo se corta por el final y no debe taparlo.
                foreach (ArchivoOfrecido a in o.Archivos) archivos.Items.Add($"{Texto.Tamano(a.Tamano)}  ·  {a.Nombre}");
                // SelectAll y SelectedRanges no existen en Uno (Linux): se marca y se lee por SelectedItems.
                foreach (object x in archivos.Items) archivos.SelectedItems.Add(x);
                CheckBox confiar = new() { Content = "Guardar lo suyo sin preguntar a partir de ahora" };
                StackPanel cuerpo = new() { Spacing = 10, MinWidth = 420 };
                cuerpo.Children.Add(Cabecera(o.Alias, "Huella: " + Texto.Huella(o.De)));
                cuerpo.Children.Add(new TextBlock { Text = $"Quiere enviarte {Texto.Archivos(o.Archivos.Count)} ({Texto.Tamano(o.Total)}). Desmarca lo que no quieras.", TextWrapping = TextWrapping.Wrap });
                cuerpo.Children.Add(archivos);
                cuerpo.Children.Add(new TextBlock { Text = "Se guardará en " + _ajustes.Carpeta, TextWrapping = TextWrapping.Wrap, Opacity = 0.7 });
                cuerpo.Children.Add(confiar);
                ContentDialog dialogo = new()
                {
                    XamlRoot = Raiz.XamlRoot,
                    Title = "Te quieren enviar archivos",
                    Content = cuerpo,
                    PrimaryButtonText = "Aceptar",
                    CloseButtonText = "Rechazar",
                    DefaultButton = ContentDialogButton.None, // el momento lo elige quien envía: un Intro perdido no debe aceptar
                };
                _dialogo = dialogo;
                archivos.SelectionChanged += (_, _) => dialogo.IsPrimaryButtonEnabled = archivos.SelectedItems.Count > 0;
                _ofertaEnDialogo = o.Id;
                ContentDialogResult r;
                if (ElegirEnPrueba is { } elegir)
                {
                    // Autoprueba: el diálogo se abre de verdad, se cambia la selección y se acepta.
                    dialogo.Opened += (_, _) => { elegir(archivos); dialogo.Hide(); };
                    await dialogo.ShowAsync();
                    r = ContentDialogResult.Primary;
                }
                else
                {
                    r = await dialogo.ShowAsync();
                }
                bool retirada = _ofertaEnDialogo == -1;
                _ofertaEnDialogo = -1;
                _dialogo = null;
                if (retirada) continue;
                if (r == ContentDialogResult.Primary)
                {
                    List<int> elegidos = [.. archivos.SelectedItems.Select(x => archivos.Items.IndexOf(x)).Where(i => i >= 0).Order()];
                    if (confiar.IsChecked == true) Confiar(o);
                    await AceptarAsync(o, elegidos, "Recibiendo…");
                }
                else
                {
                    await RechazarAsync(o.Id);
                }
            }
        }
        finally
        {
            _hayDialogo = false;
            _dialogo = null;
            _ofertaEnDialogo = -1;
        }
    }

    /// <summary>Avatar con iniciales, nombre y una línea pequeña debajo (la huella, para comprobarla de viva voz).</summary>
    private static Grid Cabecera(string alias, string detalle)
    {
        Grid g = new() { ColumnSpacing = 12 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        Border avatar = new() { Width = 40, Height = 40, CornerRadius = new CornerRadius(20), Background = Acento };
        avatar.Child = new TextBlock
        {
            Text = Texto.Iniciales(alias), Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        StackPanel textos = new() { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        textos.Children.Add(new TextBlock { Text = alias, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        textos.Children.Add(new TextBlock { Text = detalle, FontSize = 12, Opacity = 0.7, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(textos, 1);
        g.Children.Add(avatar);
        g.Children.Add(textos);
        return g;
    }

    private async Task RechazarAsync(long oferta)
    {
        try { if (_beam is { } b) await b.RechazarAsync(oferta); }
        catch (BeamException) { /* ya caducó o se retiró */ }
    }

    private void Confiar(Oferta o)
    {
        Destino? d = Destinos.FirstOrDefault(x => x.Clave == o.De);
        if (d is null) Destinos.Add(d = new Destino(o.De) { Alias = o.Alias });
        d.Guardado = d.Confianza = true;
        GuardarEquipos();
        ActualizarZona();
    }

    private async Task AceptarAsync(Oferta o, List<int> elegidos, string estado)
    {
        if (_beam is not { } beam) return;
        long total = elegidos.Sum(i => o.Archivos[i].Tamano);
        string carpeta = _ajustes.Carpeta;
        Transferencia t = new(o.Id, true, $"De {o.Alias}: {Texto.Archivos(elegidos.Count)}, {Texto.Tamano(total)}", total) { Estado = estado, Carpeta = carpeta };
        Insertar(t);
        try
        {
            Directory.CreateDirectory(carpeta);
            await beam.ResponderAsync(o.Id, elegidos, carpeta);
        }
        catch (Exception ex) when (ex is BeamException or IOException or UnauthorizedAccessException)
        {
            t.Activa = false;
            t.Fallo = true;
            t.Progreso = 100;
            t.Estado = ex is BeamException { Codigo: "espacio" } ? "No hay espacio libre suficiente en el disco" : "No se pudo aceptar: " + ex.Message;
            // Sin respuesta, la oferta seguiría ocupando un hueco de los 4 hasta caducar; así el que envía se entera ya.
            await RechazarAsync(o.Id);
        }
    }

    private void AlRetirarOferta(long id)
    {
        if (_ofertaEnDialogo == id)
        {
            _ofertaEnDialogo = -1;
            _dialogo?.Hide();
            Avisar("Quien enviaba lo canceló.", InfoBarSeverity.Informational);
        }
        else if (_pendientes.Any(x => x.Id == id))
        {
            Oferta[] resto = [.. _pendientes.Where(x => x.Id != id)];
            _pendientes.Clear();
            foreach (Oferta x in resto) _pendientes.Enqueue(x);
        }
    }

    // ---------- Avance ----------

    private void Insertar(Transferencia t)
    {
        t.Red = _red;
        Transferencias.Insert(0, t);
        if (_sinFila.Remove(t.Id, out List<object>? eventos))
            foreach (object e in eventos) AlEvento(t.Id, e);
    }

    private void AlEvento(long id, object e)
    {
        Transferencia? t = Fila(Transferencias, id, _red);
        if (t is null)
        {
            if (_sinFila.Count < MaxSinFila || _sinFila.ContainsKey(id))
            {
                if (!_sinFila.TryGetValue(id, out List<object>? l)) _sinFila[id] = l = [];
                if (l.Count < 64) l.Add(e);
            }
            return;
        }
        switch (e)
        {
            case Respuesta r: AlResponder(t, r); break;
            case Avance a: AlAvanzar(t, a); break;
            case Fin f: AlTerminar(t, f); break;
        }
    }

    /// <summary>La fila de un id en la red abierta ahora: las de antes de reabrirla siguen en la lista con ids que se repiten.</summary>
    internal static Transferencia? Fila(IEnumerable<Transferencia> filas, long id, int red) =>
        filas.FirstOrDefault(x => x.Id == id && x.Red == red);

    private static void AlResponder(Transferencia t, Respuesta r)
    {
        if (r.Rechazada) return; // el rechazo llega también como fin
        t.Aceptados = r.Aceptados.Count;
        t.Estado = t.Aceptados == t.Archivos ? "Enviando…" : $"Aceptó {t.Aceptados} de {t.Archivos}; enviando…";
    }

    private static void AlAvanzar(Transferencia t, Avance a)
    {
        if (!t.Activa) return;
        DateTime ahora = DateTime.UtcNow;
        double seg = (ahora - t.CuandoAntes).TotalSeconds;
        if (t.CuandoAntes != default && seg > 0.2)
        {
            double ritmo = Math.Max(0, a.Bytes - t.BytesAntes) / seg;
            t.Ritmo = t.Ritmo == 0 ? ritmo : 0.7 * t.Ritmo + 0.3 * ritmo; // suavizado para que no salte
        }
        if (t.CuandoAntes == default || seg > 0.2)
        {
            t.BytesAntes = a.Bytes;
            t.CuandoAntes = ahora;
        }
        t.Total = a.Total;
        t.Progreso = a.Total == 0 ? 0 : 100.0 * a.Bytes / a.Total;
        string ritmoTexto = t.Ritmo > 0 ? $" · {Texto.Tamano((long)t.Ritmo)}/s · quedan {Texto.Duracion((a.Total - a.Bytes) / t.Ritmo)}" : "";
        t.Estado = $"{Texto.Tamano(a.Bytes)} de {Texto.Tamano(a.Total)}{ritmoTexto}";
    }

    /// <summary>Sin bytes nuevos no llega ningún «avance»: la velocidad y el «quedan» de hace un rato serían mentira.</summary>
    internal static void MarcarAtascadas(IEnumerable<Transferencia> filas, DateTime ahora)
    {
        foreach (Transferencia t in filas)
        {
            if (!t.Activa || t.Ritmo <= 0 || (ahora - t.CuandoAntes).TotalSeconds <= 5) continue;
            t.Ritmo = 0;
            t.CuandoAntes = default; // al volver el avance, la medida empieza de cero
            t.Estado = t.Estado.Split(" · ")[0] + " · sin avance";
        }
    }

    private static void AlTerminar(Transferencia t, Fin f)
    {
        t.Activa = false;
        t.Ok = f.Ok;
        if (f.Ok)
        {
            t.Progreso = 100;
            t.Estado = t.Entrante ? $"Recibido en {t.Carpeta}"
                : t.Aceptados < t.Archivos ? $"Enviado: aceptó {t.Aceptados} de {t.Archivos}" : "Enviado";
            if (t.Entrante && f.Rutas.Count > 0) t.Mostrar = f.Rutas[0];
        }
        else
        {
            t.Fallo = true;
            t.Progreso = 100; // barra entera en rojo: se ve de un vistazo que no salió
            // En un envío, «disco» es tanto no poder leer el archivo aquí como que el otro no pudiera guardarlo.
            t.Estado = !t.Entrante && f.Error == "disco" ? "No se pudo leer un archivo de este equipo, o el otro equipo no pudo guardarlo" : Texto.Error(f.Error);
        }
    }

    private async void Cancelar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Transferencia t || _beam is not { } b) return;
        try { await b.CancelarAsync(t.Id); }
        catch (BeamException) { /* ya había terminado */ }
    }

    private void Mostrar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Transferencia { Mostrar: { } ruta }) return;
        Plataforma.Mostrar(ruta);
    }

    // ---------- Ajustes ----------

    private async void AbrirAjustes_Click(object sender, RoutedEventArgs e)
    {
        if (_hayDialogo) return;
        TextBox alias = new() { Header = "Nombre con el que te ven los demás", Text = _ajustes.Alias, MaxLength = 64 };
        TextBox carpeta = new() { Header = "Carpeta donde se guarda lo recibido", Text = _ajustes.Carpeta };
        ComboBox rele = new() { Header = "Conexión", HorizontalAlignment = HorizontalAlignment.Stretch };
        rele.Items.Add("Tu red e internet (relé público de n0 para encontrarse)");
        rele.Items.Add("Sin relé: tu red y tickets con dirección directa");
        rele.Items.Add("Tu red e internet con tu propio relé");
        rele.SelectedIndex = _ajustes.Rele == "ninguno" ? 1 : EsUrl(_ajustes.Rele) ? 2 : 0;
        TextBox url = new() { Header = "Dirección de tu relé", PlaceholderText = "https://rele.ejemplo.com", Text = EsUrl(_ajustes.Rele) ? _ajustes.Rele : "" };
        CheckBox soloRele = new() { Content = "Que todo pase por mi relé (oculta mi IP)", IsChecked = _ajustes.SoloRele };
        void Propio() => url.Visibility = soloRele.Visibility = rele.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        rele.SelectionChanged += (_, _) => Propio();
        Propio();
        NumberBox limite = new()
        {
            Header = "Límite de subida en MB/s (0, sin límite; como mínimo 0,1)",
            Value = _ajustes.LimiteSubidaMBs,
            Minimum = 0,
            Maximum = 10_000,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };
        StackPanel cuerpo = new() { Spacing = 12, MinWidth = 420 };
        cuerpo.Children.Add(alias);
        cuerpo.Children.Add(carpeta);
        cuerpo.Children.Add(rele);
        cuerpo.Children.Add(url);
        cuerpo.Children.Add(soloRele);
        cuerpo.Children.Add(limite);
        ContentDialog d = new()
        {
            XamlRoot = Raiz.XamlRoot,
            Title = "Ajustes",
            Content = cuerpo,
            PrimaryButtonText = "Guardar",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Primary,
        };
        ContentDialogResult r;
        _hayDialogo = true;
        try
        {
            r = await d.ShowAsync();
        }
        finally
        {
            _hayDialogo = false;
        }
        if (r == ContentDialogResult.Primary)
        {
            List<string> avisos = []; // solo hay un InfoBar: lo que no se pudo guardar se dice junto, no uno encima de otro
            string nuevo = rele.SelectedIndex switch { 1 => "ninguno", 2 => url.Text.Trim(), _ => "n0" };
            if (rele.SelectedIndex == 2)
            {
                if (Uri.TryCreate(nuevo, UriKind.Absolute, out Uri? u) && u.Scheme == Uri.UriSchemeHttps)
                {
                    nuevo = u.AbsoluteUri; // esquema y host en minúsculas, como los espera beamline-red
                }
                else
                {
                    avisos.Add("La dirección del relé tiene que empezar por https://. No se cambió la conexión.");
                    nuevo = _ajustes.Rele;
                }
            }
            // Por debajo de 0,1 MiB/s un bloque de 16 KiB tardaría tanto que el otro lado daría el envío por perdido.
            double mbs = double.IsNaN(limite.Value) || limite.Value <= 0 ? 0 : Math.Max(0.1, limite.Value);
            // Una carpeta que no vale haría fallar todas las recepciones, también las que se guardan sin preguntar.
            string? ruta = Texto.Carpeta(carpeta.Text);
            try
            {
                if (ruta is not null) Directory.CreateDirectory(ruta);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                ruta = null;
            }
            if (ruta is null && carpeta.Text.Trim().Length > 0)
                avisos.Add("Esa carpeta no vale: tiene que ser una ruta completa en la que se pueda escribir. Se deja la anterior.");
            string propios = string.Join(" ", avisos);
            if (avisos.Count > 0) Avisar(propios, InfoBarSeverity.Warning);
            await AplicarAjustesAsync(alias.Text.Trim(), ruta ?? "", nuevo, soloRele.IsChecked == true, mbs);
            // Si al aplicar salió otro aviso (no se guardó, no abrió la red, «al volver a abrir»), los propios se le anteponen.
            if (avisos.Count > 0 && Aviso.IsOpen && Aviso.Message != propios)
                Avisar(propios + " " + Aviso.Message, Aviso.Severity == InfoBarSeverity.Error ? InfoBarSeverity.Error : InfoBarSeverity.Warning);
        }
        if (_pendientes.Count > 0 && !_hayDialogo) _ = MostrarOfertasAsync(); // ofertas llegadas con Ajustes abierto
    }

    private async Task AplicarAjustesAsync(string alias, string carpeta, string rele, bool soloRele, double limiteMBs)
    {
        bool reabrir = (alias.Length > 0 && alias != _ajustes.Alias) || rele != _ajustes.Rele
            || soloRele != _ajustes.SoloRele || limiteMBs != _ajustes.LimiteSubidaMBs;
        if (alias.Length > 0) _ajustes.Alias = alias;
        if (carpeta.Length > 0) _ajustes.Carpeta = carpeta;
        _ajustes.Rele = rele;
        _ajustes.SoloRele = soloRele;
        _ajustes.LimiteSubidaMBs = limiteMBs;
        bool guardado = GuardarEquipos();
        if (!reabrir) return;
        // Espera a la apertura en marcha (el arranque u otro guardado): la última siempre abre con los ajustes vigentes.
        await _turnoRed.WaitAsync();
        try
        {
            // Se mira con el turno ya tomado: la red que acaba de abrir pudo traer una oferta durante la espera.
            if (Transferencias.Any(t => t.Activa) || _pendientes.Count > 0 || _ofertaEnDialogo != -1)
            {
                // Sin guardar, «al volver a abrir» sería falso: se deja a la vista el aviso de que no se guardó.
                if (guardado) Avisar("El nombre, la conexión y el límite se aplican al volver a abrir BeamLine, para no cortar lo que está en curso.", InfoBarSeverity.Informational);
                return;
            }
            await CerrarAsync();
            _sinFila.Clear();
            foreach (Destino x in Destinos.Where(x => x.Cercano).ToList()) AlCambiarCercano(new Cercano(x.Clave, x.Alias, false));
            await AbrirBeamAsync();
        }
        finally
        {
            _turnoRed.Release();
        }
    }

    internal void Avisar(string texto, InfoBarSeverity nivel)
    {
        Aviso.Message = texto;
        Aviso.Severity = nivel;
        Aviso.IsOpen = true;
    }

    // ---------- Para la autoprueba ----------

    internal Beam? Red => _beam;

    /// <summary>Solo autoprueba: en vez de esperar al usuario, cambia la selección del diálogo de una oferta y la acepta.</summary>
    internal Action<ListView>? ElegirEnPrueba { get; set; }
    internal Ajustes AjustesActuales => _ajustes;

    internal void AnadirConfianza(string clave, string billete, string alias)
    {
        Destino d = new(clave) { Alias = alias, Billete = billete, Guardado = true, Confianza = true };
        Destinos.Add(d);
        ListaDestinos.SelectedItems.Add(d);
        ActualizarZona();
    }
}
