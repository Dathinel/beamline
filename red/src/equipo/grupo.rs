//! Envío a varios a la vez (docs/protocolo.md §7): cada receptor baja su trozo de cada archivo del emisor y el
//! resto de los otros receptores, así el emisor sube cada byte más o menos una vez.

use super::*;
use iroh_blobs::{
    api::proto::Bitfield,
    protocol::{ChunkRanges, ChunkRangesExt, GetRequest, ObserveRequest, RangeSpec},
};

/// Como mucho tantos receptores en un envío a varios.
pub const MAX_GRUPO: usize = 8;
/// Por debajo de esto no compensa repartir: se baja entero del emisor.
pub const MIN_REPARTO: u64 = 4 << 20;
/// Sin novedades del trozo de otro receptor en este tiempo, se pide al emisor.
const ESPERA_TROZO: Duration = Duration::from_secs(30);
/// Si otro receptor no tiene ni un trozo en este tiempo (por ejemplo, porque ya tenía el archivo y se lo saltó),
/// se pide al emisor sin esperar más.
const ESPERA_PRIMERO: Duration = Duration::from_secs(10);
/// Lo que se espera a que la conexión con otro receptor vaya directa cuando el relé es el de n0.
const ESPERA_DIRECTA_PAR: Duration = Duration::from_secs(5);
/// Ritmo mínimo que se le aguanta a otro receptor; más lento, su trozo se pide al emisor.
const RITMO_MINIMO: u64 = 512 << 10;
/// Lo que un receptor sigue sirviendo a los demás después de terminar.
pub const COMPARTIR: Duration = Duration::from_secs(120);
/// Trozos alineados a los bloques de 16 KiB del almacén.
const BLOQUE: u64 = 16;

pub struct Grupo {
    pub miembros: Vec<EndpointId>,
    pub yo: usize,
    /// Miembros a los que no se llegó o que no sirvieron su trozo: en los demás archivos se pide ya al emisor.
    pub descartados: Mutex<HashSet<EndpointId>>,
    /// Miembros que se negaron a contestar durante toda la espera (no aceptaron, o no eligieron ese archivo): en los
    /// demás archivos se les pregunta una vez, sin repreguntar.
    pub negados: Mutex<HashSet<EndpointId>>,
}

impl Grupo {
    /// Lee el «grupo» de una oferta: billetes de todos los receptores, en orden, con este equipo una vez y sin el
    /// que envía. Las direcciones se dan a la memoria del endpoint solo si se acepta (`atender_oferta`).
    #[allow(clippy::type_complexity)]
    pub fn leer(
        m: &Value,
        yo: EndpointId,
        de: EndpointId,
    ) -> Result<Option<(Self, Vec<EndpointAddr>)>, ()> {
        let Some(lista) = m.get("grupo") else {
            return Ok(None);
        };
        let lista = lista
            .as_array()
            .filter(|l| (2..=MAX_GRUPO).contains(&l.len()))
            .ok_or(())?;
        let mut addrs = Vec::with_capacity(lista.len());
        for b in lista {
            addrs.push(b.as_str().and_then(billete::leer).ok_or(())?);
        }
        let miembros: Vec<EndpointId> = addrs.iter().map(|a| a.id).collect();
        let unicos: HashSet<_> = miembros.iter().collect();
        if unicos.len() != miembros.len() || unicos.contains(&de) {
            return Err(());
        }
        let yo = miembros.iter().position(|m| *m == yo).ok_or(())?;
        Ok(Some((
            Grupo {
                miembros,
                yo,
                descartados: Mutex::default(),
                negados: Mutex::default(),
            },
            addrs,
        )))
    }

    /// El trozo `k` de un blob de `tamano` bytes, en chunks de 1 KiB alineados a bloques. El último acaba justo en
    /// el último chunk del blob, para que «lo tiene entero» se cumpla aunque el tamaño no sea múltiplo de 16 KiB.
    pub fn trozo(&self, k: usize, tamano: u64) -> ChunkRanges {
        let bloques = tamano.div_ceil(1024 * BLOQUE);
        let n = self.miembros.len() as u64;
        let (a, b) = (bloques * k as u64 / n, bloques * (k as u64 + 1) / n);
        let fin = (b * BLOQUE).min(tamano.div_ceil(1024));
        ChunkRanges::chunks(a * BLOQUE..fin)
    }
}

/// Cuenta novedades (trozos que llegan, avisos de `observe`) para que la inactividad no salte mientras el grupo avanza.
#[derive(Default)]
struct Senal(AtomicU64);

impl Senal {
    fn hay(&self) {
        self.0.fetch_add(1, Ordering::Relaxed);
    }
}

impl Equipo {
    /// Baja `a` repartido con el grupo: su trozo del emisor, los demás de quien los tiene (o del emisor si no
    /// llegan) y lo que falte al final, del emisor.
    #[allow(clippy::too_many_arguments)]
    pub(super) async fn bajar_en_grupo(
        &self,
        id: u64,
        de: EndpointId,
        a: &Archivo,
        grupo: &Grupo,
        antes: u64,
        total: u64,
        cancelar: &CancellationToken,
    ) -> Result<(), &'static str> {
        let senal = Senal::default();
        let senal = &senal;
        let trabajo = async {
            let partes = (0..grupo.miembros.len()).map(|k| async move {
                let rango = grupo.trozo(k, a.tamano);
                if k == grupo.yo {
                    return self.bajar_rango(a.hash, rango, vec![de], None, senal).await;
                }
                let par = grupo.miembros[k];
                let descartado = grupo.descartados.lock().unwrap().contains(&par);
                let listo = if descartado {
                    Some(false)
                } else {
                    self.esperar_trozo(grupo, par, a.hash, &rango, senal).await
                };
                // Con tope: un par que sirve a goteo no frena; lo que no dio, lo da el emisor.
                let bytes = a.tamano.div_ceil(grupo.miembros.len() as u64);
                let tope = ESPERA_TROZO.max(Duration::from_secs(bytes / RITMO_MINIMO));
                match listo {
                    Some(true) => {
                        if self
                            .bajar_rango(a.hash, rango.clone(), vec![par], Some(tope), senal)
                            .await
                            .is_ok()
                        {
                            return Ok(());
                        }
                        grupo.descartados.lock().unwrap().insert(par);
                    }
                    // No tener el trozo a tiempo no descarta: pudo saltarse este archivo por tenerlo ya.
                    Some(false) => {}
                    None => {
                        grupo.descartados.lock().unwrap().insert(par);
                    }
                }
                self.bajar_rango(a.hash, rango, vec![de], None, senal).await
            });
            for r in n0_future::join_all(partes).await {
                r?;
            }
            self.bajar_rango(a.hash, ChunkRanges::all(), vec![de], None, senal)
                .await
        };
        tokio::pin!(trabajo);
        let mut reloj = tokio::time::interval(AVANCE);
        let mut recibido = 0;
        let mut novedades = 0;
        let mut quieto = tokio::time::Instant::now();
        loop {
            tokio::select! {
                r = &mut trabajo => { r?; break; }
                _ = reloj.tick() => {
                    let n = self.0.store.remote().local(a.hash).await.map_err(|_| "disco")?.local_bytes();
                    if n > a.tamano {
                        return Err("tamano");
                    }
                    let s = senal.0.load(Ordering::Relaxed);
                    if n > recibido || s != novedades {
                        if n > recibido {
                            recibido = n;
                            self.emitir(json!({"type": "avance", "id": id, "bytes": (antes + n).min(total), "total": total}));
                        }
                        novedades = s;
                        quieto = tokio::time::Instant::now();
                    } else if quieto.elapsed() > self.0.inactividad {
                        return Err("red");
                    }
                }
                _ = cancelar.cancelled() => return Err("cancelado"),
            }
        }
        let local = self
            .0
            .store
            .remote()
            .local(a.hash)
            .await
            .map_err(|_| "disco")?;
        if local.local_bytes() > a.tamano {
            return Err("tamano");
        }
        if !local.is_complete() || local.local_bytes() != a.tamano {
            return Err("red");
        }
        Ok(())
    }

    async fn bajar_rango(
        &self,
        hash: Hash,
        rango: ChunkRanges,
        fuentes: Vec<EndpointId>,
        tope: Option<Duration>,
        senal: &Senal,
    ) -> Result<(), &'static str> {
        if rango.is_empty() {
            return Ok(());
        }
        let bajar = async {
            let mut s = self
                .0
                .store
                .downloader(self.0.router.endpoint())
                .download(GetRequest::blob_ranges(hash, rango), fuentes)
                .stream()
                .await
                .map_err(|_| "red")?;
            while let Some(i) = s.next().await {
                match i {
                    DownloadProgressItem::Error(_) | DownloadProgressItem::DownloadError => {
                        return Err("red");
                    }
                    DownloadProgressItem::Progress(_) => senal.hay(),
                    _ => {}
                }
            }
            Ok(())
        };
        match tope {
            Some(t) => tokio::time::timeout(t, bajar).await.map_err(|_| "red")?,
            None => bajar.await,
        }
    }

    /// Mira con `observe` si `par` ya tiene `rango`. Lo da por perdido si se va, no tiene nada en un rato, deja de
    /// avanzar o tarda demasiado. Si se niega antes de contestar nada es que aún no ha aceptado la oferta (solo da
    /// permisos al aceptar): se le vuelve a preguntar hasta `ESPERA_PRIMERO`, como a uno que todavía no tiene nada.
    /// Así quien acepta primero no pide al emisor los trozos de los que aceptan unos segundos después.
    /// `None` si no se pudo conectar con él o, con el relé de n0, no se llegó a él directo.
    /// Un par que agotó esa espera sin contestar queda en `grupo.negados`: en los demás archivos se le pregunta una
    /// sola vez, para que uno que rechazó no cueste 10 s por archivo. Si vuelve a contestar, sale de ahí.
    async fn esperar_trozo(
        &self,
        grupo: &Grupo,
        par: EndpointId,
        hash: Hash,
        rango: &ChunkRanges,
        senal: &Senal,
    ) -> Option<bool> {
        let ep = self.0.router.endpoint();
        let tope = tokio::time::Instant::now() + INACTIVIDAD / 2;
        let negado = grupo.negados.lock().unwrap().contains(&par);
        // Los 10 s cuentan desde que hay conexión: llegar a un par lento (relé, NAT) no se come su plazo.
        let mut primero: Option<tokio::time::Instant> = None;
        loop {
            let plazo = match primero {
                None => ESPERA_CONEXION,
                Some(p) => p.saturating_duration_since(tokio::time::Instant::now()),
            };
            let conn = match tokio::time::timeout(plazo, ep.connect(par, iroh_blobs::ALPN)).await {
                Ok(Ok(c)) => c,
                // En una repregunta ya se le alcanzó una vez: no llegar a tiempo no lo descarta, pero sigue sin
                // haber contestado.
                _ if primero.is_some() => {
                    grupo.negados.lock().unwrap().insert(par);
                    return Some(false);
                }
                _ => return None,
            };
            if self.0.exigir_directa && primero.is_none() {
                // shortcut: se mira esta conexión; la del descargador va al mismo par por el mismo socket.
                let hasta = tokio::time::Instant::now() + ESPERA_DIRECTA_PAR;
                while !conn.paths().iter().any(|p| p.is_selected() && p.is_ip()) {
                    // No hay ruta directa con este par: no depende del archivo, así que se descarta.
                    if tokio::time::Instant::now() >= hasta {
                        return None;
                    }
                    tokio::time::sleep(Duration::from_millis(200)).await;
                }
            }
            let pedido = ObserveRequest {
                hash,
                ranges: RangeSpec::new(rango.clone()),
            };
            let p = *primero.get_or_insert_with(|| tokio::time::Instant::now() + ESPERA_PRIMERO);
            let vivo = conn.clone();
            let s = self.0.store.remote().observe(conn, pedido);
            match esperar_bitfields(s, rango, senal, p, tope).await {
                Some(listo) => {
                    grupo.negados.lock().unwrap().remove(&par);
                    return Some(listo);
                }
                // Quien no ha aceptado cierra la conexión entera (`ClientConnected`); si sigue abierta, aceptó pero
                // no da este archivo (no lo eligió, o ya lo tenía): no hay nada que esperar.
                None if vivo.close_reason().is_none() && tokio::time::Instant::now() < p => {
                    return Some(false);
                }
                None if !negado && tokio::time::Instant::now() + REPREGUNTA < p => {
                    tokio::time::sleep(REPREGUNTA).await
                }
                None => {
                    grupo.negados.lock().unwrap().insert(par);
                    return Some(false);
                }
            }
        }
    }
}

/// Cada cuánto se vuelve a preguntar a un par que todavía no ha aceptado la oferta.
const REPREGUNTA: Duration = Duration::from_millis(500);

/// Sigue los avisos de `observe` hasta que el par tiene `rango` entero. Sin novedades se le espera hasta `primero` y
/// después `ESPERA_TROZO` desde la última; la señal solo se renueva si avanza de verdad. Nunca pasa de `tope`, por
/// debajo de la inactividad del emisor: un par lento u hostil no puede tener parado a este equipo hasta que el emisor
/// dé su envío por perdido. `None` si el par corta o calla sin dar ningún aviso (no ha aceptado todavía).
async fn esperar_bitfields(
    s: impl n0_future::Stream<Item = std::io::Result<Bitfield>>,
    rango: &ChunkRanges,
    senal: &Senal,
    primero: tokio::time::Instant,
    tope: tokio::time::Instant,
) -> Option<bool> {
    tokio::pin!(s);
    let mut hasta = primero;
    let mut tiene = ChunkRanges::empty();
    let mut contesto = false;
    loop {
        match tokio::time::timeout_at(hasta.min(tope), s.next()).await {
            Ok(Some(Ok(b))) => {
                contesto = true;
                let nuevo = (rango.clone() & b.ranges) | tiene.clone();
                if nuevo != tiene {
                    tiene = nuevo;
                    senal.hay();
                    hasta = tokio::time::Instant::now() + ESPERA_TROZO;
                }
                if tiene == *rango {
                    return Some(true);
                }
            }
            // Cortó o calló sin contestar nada: como si aún no hubiera aceptado.
            _ if !contesto => return None,
            // shortcut: un miembro hostil que contesta un aviso vacío y calla cuesta 10 s por archivo (como antes);
            // descartarlo por eso descartaría también a uno honrado que tarda en empezar.
            _ => return Some(false),
        }
    }
}

#[cfg(test)]
mod pruebas {
    use super::*;

    fn clave() -> EndpointId {
        SecretKey::generate().public()
    }

    fn oferta(grupo: &[EndpointId]) -> Value {
        json!({"grupo": grupo.iter().map(|k| billete::crear(&EndpointAddr::new(*k))).collect::<Vec<_>>()})
    }

    #[test]
    fn los_trozos_cubren_todo_sin_solaparse() {
        for n in 2..=MAX_GRUPO {
            let g = Grupo {
                miembros: (0..n).map(|_| clave()).collect(),
                yo: 0,
                descartados: Mutex::default(),
                negados: Mutex::default(),
            };
            for tamano in [
                1u64,
                1023,
                1024,
                16 << 10,
                MIN_REPARTO,
                MIN_REPARTO + 777,
                1 << 30,
            ] {
                let mut todo = ChunkRanges::empty();
                for k in 0..n {
                    let t = g.trozo(k, tamano);
                    assert!(
                        (t.clone() & todo.clone()).is_empty(),
                        "solapa en {n}/{tamano}"
                    );
                    todo |= t;
                }
                let fin = tamano.div_ceil(1024);
                assert_eq!(todo, ChunkRanges::chunks(0..fin), "{n}/{tamano}");
            }
        }
    }

    /// Un par que manda ya, y después cada 29 s, lo que diga `aviso(i)`, sin acabar nunca.
    fn cada_29_s(
        aviso: impl Fn(u64) -> ChunkRanges,
    ) -> impl n0_future::Stream<Item = std::io::Result<Bitfield>> {
        n0_future::stream::unfold(0u64, move |i| {
            let b = Bitfield::new(aviso(i), 1 << 40);
            async move {
                if i > 0 {
                    tokio::time::sleep(Duration::from_secs(29)).await;
                }
                Some((Ok(b), i + 1))
            }
        })
    }

    /// Plazos de `esperar_bitfields` contados desde ahora, como los pone `esperar_trozo`.
    fn plazos() -> (tokio::time::Instant, tokio::time::Instant) {
        let ahora = tokio::time::Instant::now();
        (ahora + ESPERA_PRIMERO, ahora + INACTIVIDAD / 2)
    }

    #[tokio::test(start_paused = true)]
    async fn un_par_que_no_avanza_o_tarda_demasiado_no_retiene_el_trozo() {
        let inicio = tokio::time::Instant::now();
        // Repite el mismo aviso parcial: se le deja a los 30 s del primero y la señal solo cuenta ese.
        let senal = Senal::default();
        let rango = ChunkRanges::chunks(0..32);
        let (p, t) = plazos();
        let s = cada_29_s(|_| ChunkRanges::chunks(0..16));
        assert_eq!(
            esperar_bitfields(s, &rango, &senal, p, t).await,
            Some(false)
        );
        assert_eq!(inicio.elapsed(), ESPERA_TROZO);
        assert_eq!(senal.0.load(Ordering::Relaxed), 1);

        // Avanza un poco cada vez pero no acaba: se le deja a la mitad de la inactividad del emisor.
        let inicio = tokio::time::Instant::now();
        let rango = ChunkRanges::chunks(0..1 << 20);
        let (p, t) = plazos();
        let s = cada_29_s(|i| ChunkRanges::chunks(0..i + 1));
        assert_eq!(
            esperar_bitfields(s, &rango, &senal, p, t).await,
            Some(false)
        );
        assert_eq!(inicio.elapsed(), INACTIVIDAD / 2);

        // Y el que sí lo tiene entero se acepta al primer aviso.
        let rango = ChunkRanges::chunks(0..32);
        let (p, t) = plazos();
        let s = cada_29_s(|_| ChunkRanges::chunks(0..32));
        assert_eq!(esperar_bitfields(s, &rango, &senal, p, t).await, Some(true));
    }

    /// Un par que corta antes de contestar (aún no aceptó) da `None` para volver a preguntarle; si corta después de
    /// algún aviso, se le da por perdido.
    #[tokio::test(start_paused = true)]
    async fn un_par_que_aun_no_acepto_se_vuelve_a_preguntar() {
        let senal = Senal::default();
        let rango = ChunkRanges::chunks(0..32);
        let (p, t) = plazos();
        let negado = n0_future::stream::iter([Err(std::io::Error::other("permiso"))]);
        assert_eq!(esperar_bitfields(negado, &rango, &senal, p, t).await, None);
        let (p, t) = plazos();
        let vacio = n0_future::stream::iter(Vec::<std::io::Result<Bitfield>>::new());
        assert_eq!(esperar_bitfields(vacio, &rango, &senal, p, t).await, None);
        // Callado sin contestar nada: igual que el que se niega, pero al agotar la espera.
        let (p, t) = plazos();
        let inicio = tokio::time::Instant::now();
        let mudo = n0_future::stream::pending::<std::io::Result<Bitfield>>();
        assert_eq!(esperar_bitfields(mudo, &rango, &senal, p, t).await, None);
        assert_eq!(inicio.elapsed(), ESPERA_PRIMERO);
        let (p, t) = plazos();
        let parcial = n0_future::stream::iter([
            Ok(Bitfield::new(ChunkRanges::chunks(0..16), 1 << 40)),
            Err(std::io::Error::other("se fue")),
        ]);
        assert_eq!(
            esperar_bitfields(parcial, &rango, &senal, p, t).await,
            Some(false)
        );
    }

    #[test]
    fn un_grupo_hostil_se_rechaza() {
        let (yo, de, otro) = (clave(), clave(), clave());
        assert!(Grupo::leer(&json!({}), yo, de).unwrap().is_none());
        let bien = Grupo::leer(&oferta(&[otro, yo]), yo, de).unwrap().unwrap();
        assert_eq!(bien.0.yo, 1);
        for malo in [
            oferta(&[otro]),           // uno solo no es grupo
            oferta(&[otro, clave()]),  // sin este equipo
            oferta(&[yo, de]),         // con el que envía
            oferta(&[yo, otro, otro]), // repetido
            oferta(
                &(0..=MAX_GRUPO)
                    .map(|_| clave())
                    .chain([yo])
                    .collect::<Vec<_>>(),
            ), // demasiados
            json!({"grupo": [billete::crear(&EndpointAddr::new(yo)), "beam1basura"]}),
            json!({"grupo": "no es una lista"}),
        ] {
            assert!(Grupo::leer(&malo, yo, de).is_err(), "{malo}");
        }
    }
}
