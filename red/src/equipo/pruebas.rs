use super::*;

struct Carpeta(PathBuf);

impl Carpeta {
    fn nueva() -> Self {
        let p = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("target")
            .join(format!("regresion-{}", rand::random::<u64>()));
        std::fs::create_dir_all(&p).unwrap();
        Self(p)
    }
}

impl Drop for Carpeta {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn config(c: &Carpeta, alias: &str) -> Config {
    Config {
        identidad: SecretKey::generate(),
        alias: alias.into(),
        almacen: c.0.join(alias),
        rele: Rele::Ninguno,
        solo_rele: false,
        mdns: false,
        tamano_max: u64::MAX,
        inseguro: false,
        limpieza: Duration::from_millis(50),
        espera_respuesta: Duration::from_secs(10),
        limite_subida: None,
    }
}

async fn equipo(c: &Carpeta, alias: &str, plazo: Duration) -> Equipo {
    Equipo::abrir_con_plazo(config(c, alias), plazo)
        .await
        .unwrap()
}

async fn evento(e: &Equipo, tipo: &str) -> Value {
    tokio::time::timeout(Duration::from_secs(15), async {
        loop {
            let eventos = e.recibir(Duration::from_secs(1), &Notify::new()).await;
            if let Some(ev) = eventos.into_iter().find(|ev| ev["type"] == tipo) {
                return ev;
            }
        }
    })
    .await
    .unwrap()
}

async fn ofrecer_manual(
    a: &Endpoint,
    b: &Equipo,
    hash: Hash,
    tamano: u64,
) -> (Connection, SendStream, RecvStream) {
    let conn = a.connect(b.0.router.endpoint().addr(), ALPN).await.unwrap();
    let (mut tx, rx) = conn.open_bi().await.unwrap();
    escribir(
        &mut tx,
        &json!({"type": "oferta", "version": 1, "alias": "par", "archivos": [
            {"nombre": "a.bin", "tamano": tamano, "hash": hash.to_hex()}
        ]}),
    )
    .await
    .unwrap();
    (conn, tx, rx)
}

fn pendiente(e: &Equipo, id: u64, tamano: u64) -> oneshot::Receiver<Respuesta> {
    {
        let mut eventos = e.0.eventos.lock().unwrap();
        if !eventos.reservas.contains_key(&id) {
            assert!(eventos.reservar(id));
        }
    }
    let (tx, rx) = oneshot::channel();
    e.0.pendientes.lock().unwrap().insert(
        id,
        Pendiente {
            responder: tx,
            cancelar: CancellationToken::new(),
            archivos: vec![("a.bin".into(), tamano, 0)],
        },
    );
    rx
}

#[test]
fn rechaza_union_previa_sin_escribir_fuera() {
    let c = Carpeta::nueva();
    let destino = c.0.join("destino");
    let fuera = c.0.join("fuera");
    std::fs::create_dir_all(&destino).unwrap();
    std::fs::create_dir_all(&fuera).unwrap();
    let enlace = destino.join("fotos");
    #[cfg(windows)]
    {
        let salida = std::process::Command::new("powershell")
            .args(["-NoProfile", "-NonInteractive", "-Command", "New-Item -ItemType Junction -Path $env:PRUEBA_ENLACE -Target $env:PRUEBA_FUERA | Out-Null"])
            .env("PRUEBA_ENLACE", &enlace).env("PRUEBA_FUERA", &fuera).output().unwrap();
        assert!(salida.status.success(), "{:?}", salida);
    }
    #[cfg(unix)]
    std::os::unix::fs::symlink(&fuera, &enlace).unwrap();
    assert!(nombres::ruta_libre(&destino, "fotos/sub/a.txt").is_err());
    assert!(nombres::ruta_libre(&enlace, "a.txt").is_err());
    assert!(!fuera.join("sub").exists());
    assert_eq!(std::fs::read_dir(&fuera).unwrap().count(), 0);
    #[cfg(windows)]
    std::fs::remove_dir(enlace).unwrap();
    #[cfg(unix)]
    std::fs::remove_file(enlace).unwrap();
}

#[test]
fn temporales_exclusivos_y_publicacion_no_pisa() {
    use std::io::Write;
    let c = Carpeta::nueva();
    let previo = c.0.join(".beamline-42-0.beamline-parte");
    std::fs::write(&previo, b"previo").unwrap();
    let legado = c.0.join("a.txt.beamline-parte");
    std::fs::write(&legado, b"legitimo").unwrap();
    let (uno, mut f1) = Temporal::crear(&c.0, 42).unwrap();
    let (dos, mut f2) = Temporal::crear(&c.0, 42).unwrap();
    assert_ne!(uno.0, dos.0);
    f1.write_all(b"uno").unwrap();
    f2.write_all(b"dos").unwrap();
    drop((f1, f2));
    std::fs::write(c.0.join("a.txt"), b"aparecio").unwrap();
    let p1 = uno.publicar(&c.0, "a.txt", c.0.join("a.txt")).unwrap();
    let p2 = dos.publicar(&c.0, "a.txt", c.0.join("a.txt")).unwrap();
    assert_ne!(p1, p2);
    assert_eq!(std::fs::read(p1).unwrap(), b"uno");
    assert_eq!(std::fs::read(p2).unwrap(), b"dos");
    assert_eq!(std::fs::read(c.0.join("a.txt")).unwrap(), b"aparecio");
    assert_eq!(std::fs::read(previo).unwrap(), b"previo");
    assert_eq!(std::fs::read(legado).unwrap(), b"legitimo");
    let (fallido, f) = Temporal::crear(&c.0, 42).unwrap();
    let ruta = fallido.0.clone();
    drop(f);
    drop(fallido);
    assert!(!ruta.exists());
}

#[tokio::test]
async fn tamano_falso_corta_y_libera_reservas() {
    let c = Carpeta::nueva();
    let a = equipo(&c, "a", Duration::from_secs(10)).await;
    let b = equipo(&c, "b", Duration::from_secs(10)).await;
    let tag =
        a.0.store
            .blobs()
            .add_slice(vec![7u8; 32 << 20])
            .await
            .unwrap();
    let hash = tag.hash;
    let _conservar_para_medir = b.0.store.tags().temp_tag(hash).await.unwrap();
    a.autorizar(b.clave(), 1, std::iter::once(hash));
    b.0.store
        .tags()
        .set(format!("rx/{}/{}", hash.to_hex(), ahora() - 1), hash)
        .await
        .unwrap();
    let (_conn, mut tx, mut rx) = ofrecer_manual(a.0.router.endpoint(), &b, hash, 1).await;
    let o = evento(&b, "oferta").await;
    b.responder(
        o["oferta"].as_u64().unwrap(),
        vec![0],
        Some(c.0.join("destino")),
    )
    .unwrap();
    marco::leer(&mut rx, 4096, 28).await.unwrap();
    escribir(&mut tx, &json!({"type": "listo"})).await.unwrap();
    let fin = evento(&b, "fin").await;
    assert_eq!(fin["error"], "red");
    assert!(reservas(&b, hash).await.is_empty());
    assert!(!c.0.join("destino/a.bin").exists());
    let local = b.0.store.remote().local(hash).await.unwrap();
    assert!(local.local_bytes() < 32 << 20, "se descargó el blob entero");
    assert_eq!(*b.0.comprometido.lock().unwrap(), 0);
    a.cerrar().await;
    b.cerrar().await;
}

#[tokio::test]
async fn listo_tiene_plazo_y_libera_turno_con_fin_red() {
    let c = Carpeta::nueva();
    let a = equipo(&c, "a", Duration::from_secs(10)).await;
    let b = equipo(&c, "b", Duration::from_millis(150)).await;
    let (_conn, _tx, mut rx) = ofrecer_manual(a.0.router.endpoint(), &b, Hash::new(b"x"), 1).await;
    let o = evento(&b, "oferta").await;
    b.responder(
        o["oferta"].as_u64().unwrap(),
        vec![0],
        Some(c.0.join("destino")),
    )
    .unwrap();
    marco::leer(&mut rx, 4096, 28).await.unwrap();
    assert_eq!(evento(&b, "fin").await["error"], "red");
    assert_eq!(b.0.turnos_recepcion.available_permits(), TRANSFERENCIAS);
    assert_eq!(*b.0.comprometido.lock().unwrap(), 0);
    assert!(b.0.activos.lock().unwrap().is_empty());
    a.cerrar().await;
    b.cerrar().await;
}

#[derive(Debug)]
struct Mudo(Arc<Notify>);

impl ProtocolHandler for Mudo {
    async fn accept(&self, conn: Connection) -> Result<(), AcceptError> {
        self.0.notify_one();
        conn.closed().await;
        Ok(())
    }
}

#[tokio::test]
async fn descarga_inactiva_libera_turno_con_fin_red() {
    let c = Carpeta::nueva();
    let b = equipo(&c, "b", Duration::from_secs(1)).await;
    let ep = Endpoint::builder(presets::Minimal)
        .relay_mode(RelayMode::Disabled)
        .bind()
        .await
        .unwrap();
    let iniciado = Arc::new(Notify::new());
    let router = Router::builder(ep)
        .accept(iroh_blobs::ALPN, Mudo(iniciado.clone()))
        .spawn();
    let (_conn, mut tx, mut rx) = ofrecer_manual(router.endpoint(), &b, Hash::new(b"x"), 1).await;
    let o = evento(&b, "oferta").await;
    b.responder(
        o["oferta"].as_u64().unwrap(),
        vec![0],
        Some(c.0.join("destino")),
    )
    .unwrap();
    marco::leer(&mut rx, 4096, 28).await.unwrap();
    escribir(&mut tx, &json!({"type": "listo"})).await.unwrap();
    tokio::time::timeout(Duration::from_secs(3), iniciado.notified())
        .await
        .unwrap();
    assert_eq!(evento(&b, "fin").await["error"], "red");
    assert_eq!(b.0.turnos_recepcion.available_permits(), TRANSFERENCIAS);
    assert_eq!(*b.0.comprometido.lock().unwrap(), 0);
    b.cerrar().await;
    router.shutdown().await.unwrap();
}

#[tokio::test]
async fn admision_por_par_antes_del_cuerpo() {
    let c = Carpeta::nueva();
    let a = equipo(&c, "a", Duration::from_secs(10)).await;
    let b = equipo(&c, "b", Duration::from_secs(10)).await;
    let otro = equipo(&c, "otro", Duration::from_secs(10)).await;
    let mut abiertos = Vec::new();
    for _ in 0..2 {
        abiertos.push(ofrecer_manual(a.0.router.endpoint(), &b, Hash::new(b"x"), 1).await);
        evento(&b, "oferta").await;
    }
    let conn =
        a.0.router
            .endpoint()
            .connect(b.0.router.endpoint().addr(), ALPN)
            .await
            .unwrap();
    let (mut tx, mut rx) = conn.open_bi().await.unwrap();
    tx.write_all(&[0]).await.unwrap();
    let r = tokio::time::timeout(Duration::from_secs(2), marco::leer(&mut rx, 4096, 28))
        .await
        .unwrap()
        .unwrap();
    assert_eq!(r["type"], "ocupado");
    abiertos.push(ofrecer_manual(otro.0.router.endpoint(), &b, Hash::new(b"x"), 1).await);
    assert_eq!(evento(&b, "oferta").await["de"], otro.clave().to_string());
    a.cerrar().await;
    otro.cerrar().await;
    b.cerrar().await;
}

#[test]
fn cola_acotada_conserva_eventos_obligatorios() {
    let mut cola = ColaEventos::default();
    for id in 0..(MAX_EVENTOS / 2) as u64 {
        assert!(cola.reservar(id));
    }
    assert!(!cola.reservar(u64::MAX));
    for _ in 0..100 {
        cola.emitir(json!({"type": "avance"}));
    }
    assert!(cola.cola.is_empty());
    for id in 0..(MAX_EVENTOS / 2) as u64 {
        if id % 2 == 0 {
            cola.emitir(json!({"type": "oferta", "oferta": id}));
            cola.emitir(json!({"type": "oferta-retirada", "oferta": id}));
        } else {
            cola.emitir(json!({"type": "respuesta", "envio": id}));
            cola.emitir(json!({"type": "fin", "id": id}));
        }
    }
    for _ in 0..100 {
        cola.emitir(json!({"type": "cercano"}));
    }
    assert_eq!(cola.cola.len(), MAX_EVENTOS);
    for tipo in ["fin", "oferta", "respuesta", "oferta-retirada"] {
        assert_eq!(
            cola.cola.iter().filter(|e| e["type"] == tipo).count(),
            MAX_EVENTOS / 4
        );
    }
    cola.cola.clear();
    assert!(cola.reservar(u64::MAX));
}

#[tokio::test]
async fn aceptar_descuenta_espacio_comprometido_y_lo_libera() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    let libre = fs4::available_space(&c.0).unwrap();
    let rx1 = pendiente(&e, 1, libre / 3);
    let rx2 = pendiente(&e, 2, libre / 3);
    e.responder(1, vec![0], Some(c.0.join("destino"))).unwrap();
    assert_eq!(
        e.responder(2, vec![0], Some(c.0.join("destino")))
            .unwrap_err()
            .0,
        "espacio"
    );
    assert!(*e.0.comprometido.lock().unwrap() > 0);
    drop(rx1.await.unwrap());
    assert_eq!(*e.0.comprometido.lock().unwrap(), 0);
    e.responder(2, vec![0], Some(c.0.join("destino"))).unwrap();
    drop(rx2.await.unwrap());
    assert_eq!(*e.0.comprometido.lock().unwrap(), 0);
    e.cerrar().await;
}

#[tokio::test]
async fn permisos_compartidos_revocan_solo_un_envio_y_reparten_progreso() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    let de = SecretKey::generate().public();
    let h = Hash::new(b"x");
    e.autorizar(de, 1, std::iter::once(h));
    e.autorizar(de, 2, std::iter::once(h));
    e.progreso_servido(de, h, 100);
    for id in [1, 2] {
        assert_eq!(e.0.servidos.lock().unwrap()[&id][&h], 100);
    }
    e.revocar(2);
    assert_eq!(e.0.permisos.lock().unwrap()[&de][&h], HashSet::from([1]));
    e.progreso_servido(de, h, 200);
    assert_eq!(e.0.servidos.lock().unwrap()[&1][&h], 200);
    assert_eq!(e.0.servidos.lock().unwrap()[&2][&h], 100);
    e.revocar(1);
    assert!(!e.0.permisos.lock().unwrap().contains_key(&de));
    e.cerrar().await;
}

#[tokio::test]
async fn aceptar_gana_a_retirar_sin_perder_la_respuesta() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    let _eventos = e.reservar_eventos(1).unwrap();
    let mut rx = pendiente(&e, 1, 1);
    e.responder(1, vec![0], Some(c.0.join("destino"))).unwrap();
    // La caducidad ya fue elegida por select!, pero aceptar gana el bloqueo de pendientes.
    let respuesta = e.retirar(1, &mut rx);
    assert!(matches!(respuesta, Some(Respuesta::Aceptar(..))));
    assert!(e.0.eventos.lock().unwrap().cola.is_empty());
    drop(respuesta);
    let _eventos = e.reservar_eventos(2).unwrap();
    let mut rx = pendiente(&e, 2, 1);
    assert!(e.retirar(2, &mut rx).is_none());
    assert_eq!(
        e.responder(2, vec![0], Some(c.0.join("destino")))
            .unwrap_err()
            .0,
        "desconocido"
    );
    let rx = pendiente(&e, 3, 1);
    drop(rx);
    assert_eq!(
        e.responder(3, vec![0], Some(c.0.join("destino")))
            .unwrap_err()
            .0,
        "desconocido"
    );
    assert!(!e.0.activos.lock().unwrap().contains_key(&3));
    assert_eq!(*e.0.comprometido.lock().unwrap(), 0);
    e.cerrar().await;
}

#[tokio::test]
async fn aceptacion_confirmada_da_fin_aunque_se_abandone_la_tarea() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    let rx = pendiente(&e, 1, 1);
    e.responder(1, vec![0], Some(c.0.join("destino"))).unwrap();
    drop(rx);
    let fin = evento(&e, "fin").await;
    assert_eq!(fin["id"], 1);
    assert_eq!(fin["error"], "cancelado");
    assert!(e.0.activos.lock().unwrap().is_empty());
    assert_eq!(*e.0.comprometido.lock().unwrap(), 0);
    assert!(e.0.eventos.lock().unwrap().cola.is_empty());
    e.cerrar().await;
}

async fn reservas(e: &Equipo, hash: Hash) -> Vec<String> {
    e.0.store
        .tags()
        .list_prefix(format!("rx/{}/", hash.to_hex()))
        .await
        .unwrap()
        .map(|t| String::from_utf8_lossy(t.unwrap().name.as_ref()).into_owned())
        .collect()
        .await
}

#[tokio::test]
async fn completar_y_cancelar_liberan_todas_las_reservas() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    let tag = e.0.store.blobs().add_slice(b"contenido").await.unwrap();
    let h = tag.hash;
    let a = Archivo {
        nombre: "a.bin".into(),
        tamano: 9,
        hash: h,
    };
    for n in [1, 2] {
        e.0.store
            .tags()
            .set(format!("rx/{}/{}", h.to_hex(), ahora() - n), h)
            .await
            .unwrap();
    }
    e.bajar(
        1,
        e.clave(),
        &[&a],
        &c.0.join("destino"),
        None,
        &CancellationToken::new(),
    )
    .await
    .unwrap();
    assert!(reservas(&e, h).await.is_empty());
    let h2 = Hash::new(b"pendiente");
    for n in [1, 2] {
        e.0.store
            .tags()
            .set(format!("rx/{}/{}", h2.to_hex(), ahora() - n), h2)
            .await
            .unwrap();
    }
    let cancelado = CancellationToken::new();
    cancelado.cancel();
    let a = Archivo {
        nombre: "b.bin".into(),
        tamano: 9,
        hash: h2,
    };
    assert_eq!(
        e.bajar(2, e.clave(), &[&a], &c.0.join("destino"), None, &cancelado)
            .await,
        Err("cancelado")
    );
    assert!(reservas(&e, h2).await.is_empty());
    e.cerrar().await;
}

#[tokio::test]
async fn reservas_viejas_caducan_sin_reabrir() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    let h = Hash::new(b"viejo");
    let vieja = format!("rx/{}/{}", h.to_hex(), ahora() - RESERVA_DIAS * 86_400 - 10);
    e.0.store.tags().set(&vieja, h).await.unwrap();
    tokio::time::timeout(Duration::from_secs(2), async {
        while !reservas(&e, h).await.is_empty() {
            tokio::time::sleep(Duration::from_millis(10)).await;
        }
    })
    .await
    .unwrap();
    e.cerrar().await;
}

#[tokio::test]
async fn reanudar_reutiliza_sufijo_incluso_con_huecos() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    let destino = c.0.join("destino");
    std::fs::create_dir_all(&destino).unwrap();
    std::fs::write(destino.join("a.txt"), b"otro").unwrap();
    std::fs::write(destino.join("a (3).txt"), b"correcto").unwrap();
    let a = Archivo {
        nombre: "a.txt".into(),
        tamano: 8,
        hash: Hash::new(b"correcto"),
    };
    let rutas = e
        .bajar(
            1,
            e.clave(),
            &[&a],
            &destino,
            None,
            &CancellationToken::new(),
        )
        .await
        .unwrap();
    assert_eq!(rutas, [destino.join("a (3).txt").to_string_lossy()]);
    assert_eq!(std::fs::read_dir(destino).unwrap().count(), 2);
    e.cerrar().await;
}

/// Un receptor a mano: acepta, no pide ni un byte y manda latidos durante un rato antes de dar el fin.
#[derive(Debug)]
struct SoloLatidos(Duration, tokio::sync::mpsc::UnboundedSender<Value>);

impl ProtocolHandler for SoloLatidos {
    async fn accept(&self, conn: Connection) -> Result<(), AcceptError> {
        let (mut tx, mut rx) = conn.accept_bi().await.unwrap();
        let oferta = marco::leer(&mut rx, marco::MAX_PAR, 28).await.unwrap();
        self.1.send(oferta).unwrap();
        let aceptar = json!({"type": "respuesta", "aceptados": [0]});
        escribir(&mut tx, &aceptar).await.unwrap();
        marco::leer(&mut rx, 4096, 28).await.unwrap();
        let hasta = Instant::now() + self.0;
        while Instant::now() < hasta {
            let latido = json!({"type": "avance", "bytes": 0});
            escribir(&mut tx, &latido).await.unwrap();
            tokio::time::sleep(Duration::from_millis(300)).await;
        }
        let fin = json!({"type": "fin", "ok": true});
        escribir(&mut tx, &fin).await.unwrap();
        conn.closed().await;
        Ok(())
    }
}

#[tokio::test]
async fn el_latido_del_receptor_mantiene_vivo_el_envio() {
    let c = Carpeta::nueva();
    let a = equipo(&c, "a", Duration::from_secs(1)).await;
    let ep = Endpoint::builder(presets::Minimal)
        .relay_mode(RelayMode::Disabled)
        .bind()
        .await
        .unwrap();
    let (tx, mut ofertas) = tokio::sync::mpsc::unbounded_channel();
    // Tres veces el plazo de inactividad del que envía, sin pedirle nada.
    let router = Router::builder(ep)
        .accept(ALPN, SoloLatidos(Duration::from_secs(3), tx))
        .spawn();
    std::fs::write(c.0.join("a.bin"), b"contenido").unwrap();
    let id = a
        .ofrecer(
            &billete::crear(&router.endpoint().addr()),
            vec![(c.0.join("a.bin"), "a.bin".into())],
        )
        .unwrap();
    let testigo = a.0.activos.lock().unwrap()[&id].clone();
    assert_eq!(ofertas.recv().await.unwrap()["latido"], true);
    let fin = evento(&a, "fin").await;
    assert_eq!(fin["ok"], true, "{fin}");
    // Terminado el envío, su testigo queda cancelado: la tarea que vigila «todos cancelados» no se queda colgada.
    assert!(testigo.is_cancelled());
    a.cerrar().await;
    router.shutdown().await.unwrap();
}

#[tokio::test]
async fn una_oferta_que_no_cabe_en_un_marco_falla_al_ofrecer() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    let f = c.0.join("f.txt");
    std::fs::write(&f, b"x").unwrap();
    let a = SecretKey::generate().public().to_string();
    let lista = |largo: usize| -> Vec<(PathBuf, String)> {
        (0..MAX_ARCHIVOS)
            .map(|i| (f.clone(), format!("{}/{i:04}.txt", "a".repeat(largo))))
            .collect()
    };
    assert_eq!(e.ofrecer(&a, lista(195)).unwrap_err().0, "demasiado-grande");
    assert!(e.0.activos.lock().unwrap().is_empty());
    // Los mismos archivos con nombres cortos sí caben.
    let id = e.ofrecer(&a, lista(11)).unwrap();
    e.cancelar(id).unwrap();
    assert_eq!(evento(&e, "fin").await["error"], "cancelado");
    e.cerrar().await;
}

#[tokio::test]
async fn cancelar_un_destino_no_espera_a_las_huellas() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    // Sin escribir ni un byte, pero su huella tarda segundos.
    let grande = c.0.join("grande.bin");
    std::fs::File::create(&grande)
        .unwrap()
        .set_len(HUELLA_LENTA)
        .unwrap();
    // Dos destinos que no contestan: el segundo sigue esperando a la importación.
    let destinos: Vec<String> = (0..2)
        .map(|_| {
            billete::crear(
                &EndpointAddr::new(SecretKey::generate().public())
                    .with_ip_addr("127.0.0.1:9".parse().unwrap()),
            )
        })
        .collect();
    let ids = e
        .ofrecer_varios(&destinos, vec![(grande, "grande.bin".into())])
        .unwrap();
    e.cancelar(ids[0]).unwrap();
    let fin = evento(&e, "fin").await;
    assert_eq!(
        (fin["id"].as_u64(), fin["error"].as_str()),
        (Some(ids[0]), Some("cancelado"))
    );
    // La importación aún no ha terminado: no hay etiqueta temporal del archivo.
    let etiquetas = e.0.store.tags().list_temp_tags().await.unwrap();
    tokio::pin!(etiquetas);
    assert!(etiquetas.next().await.is_none());
    e.cancelar(ids[1]).unwrap();
    e.cerrar().await;
}

/// Tamaño de un archivo cuya huella tarda lo bastante para medir contra ella.
const HUELLA_LENTA: u64 = 1 << 30;

#[tokio::test]
async fn cerrar_no_libera_las_reservas() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    let h = Hash::new(b"a medias");
    e.0.store
        .tags()
        .set(format!("rx/{}/{}", h.to_hex(), ahora() - 1), h)
        .await
        .unwrap();
    let a = Archivo {
        nombre: "a.bin".into(),
        tamano: 8,
        hash: h,
    };
    let t = e.0.cerrar.child_token();
    e.0.cerrar.cancel(); // como al cerrar, pero con el almacén aún abierto
    assert_eq!(
        e.bajar(1, e.clave(), &[&a], &c.0.join("destino"), None, &t)
            .await,
        Err("cancelado")
    );
    assert!(!reservas(&e, h).await.is_empty());
    e.cerrar().await;
}

#[tokio::test]
async fn la_huella_de_lo_que_ya_existe_no_bloquea_cancelar() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    let destino = c.0.join("destino");
    std::fs::create_dir_all(&destino).unwrap();
    // Mismo nombre y tamaño que lo ofrecido, otra huella: hay que leerlo entero para saberlo.
    std::fs::File::create(destino.join("a.bin"))
        .unwrap()
        .set_len(HUELLA_LENTA)
        .unwrap();
    let a = Archivo {
        nombre: "a.bin".into(),
        tamano: HUELLA_LENTA,
        hash: Hash::new(b"otra"),
    };
    let inicio = Instant::now();
    assert!(!igual(&destino.join("a.bin"), &a));
    let huella = inicio.elapsed();
    let cancelar = CancellationToken::new();
    let elegidos = [&a];
    let inicio = Instant::now();
    let (r, _) = tokio::join!(
        e.bajar(1, e.clave(), &elegidos, &destino, None, &cancelar),
        async {
            tokio::time::sleep(Duration::from_millis(10)).await;
            cancelar.cancel();
        }
    );
    assert_eq!(r, Err("cancelado"));
    let tardo = inicio.elapsed();
    assert!(tardo < huella / 2, "tardó {tardo:?}; la huella, {huella:?}");
    e.cerrar().await;
}

#[test]
fn temporales_viejos_de_un_proceso_muerto_se_barren() {
    let c = Carpeta::nueva();
    let viejo = c.0.join(".beamline-7-0.beamline-parte");
    let reciente = c.0.join(".beamline-7-1.beamline-parte");
    let legado = c.0.join("a.txt.beamline-parte");
    let hace_dos_dias = SystemTime::now() - Duration::from_secs(2 * 86_400);
    for r in [&viejo, &reciente, &legado] {
        std::fs::write(r, b"x").unwrap();
    }
    for r in [&viejo, &legado] {
        let f = std::fs::File::options().write(true).open(r).unwrap();
        f.set_modified(hace_dos_dias).unwrap();
    }
    let (_t, _f) = Temporal::crear(&c.0, 7).unwrap();
    assert!(!viejo.exists());
    assert!(reciente.exists());
    assert!(legado.exists());
}

#[tokio::test]
async fn un_miembro_inalcanzable_se_descarta_para_los_demas_archivos() {
    let c = Carpeta::nueva();
    let a = equipo(&c, "a", Duration::from_secs(10)).await;
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    e.0.memoria.add_endpoint_info(a.0.router.endpoint().addr());
    let tamano = grupo::MIN_REPARTO;
    let tag =
        a.0.store
            .blobs()
            .add_slice(vec![7u8; tamano as usize])
            .await
            .unwrap();
    a.autorizar(e.clave(), 1, std::iter::once(tag.hash));
    let _proteccion = e.0.store.tags().temp_tag(tag.hash).await.unwrap();
    let ausente = SecretKey::generate().public();
    let g = Grupo {
        miembros: vec![e.clave(), ausente],
        yo: 0,
        descartados: Mutex::default(),
        negados: Mutex::default(),
    };
    let archivo = Archivo {
        nombre: "a.bin".into(),
        tamano,
        hash: tag.hash,
    };
    let cancelar = CancellationToken::new();
    e.bajar_en_grupo(1, a.clave(), &archivo, &g, 0, tamano, &cancelar)
        .await
        .unwrap();
    // Su trozo llegó del emisor, y en los archivos siguientes ya no se le espera.
    assert!(g.descartados.lock().unwrap().contains(&ausente));
    a.cerrar().await;
    e.cerrar().await;
}

#[tokio::test]
async fn en_grupo_lo_publicado_sigue_protegido_de_la_limpieza() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    // El primer archivo ya está en el almacén; el segundo no llega nunca, porque el otro extremo calla.
    let ep = Endpoint::builder(presets::Minimal)
        .relay_mode(RelayMode::Disabled)
        .bind()
        .await
        .unwrap();
    let callado = Router::builder(ep)
        .accept(iroh_blobs::ALPN, Mudo(Arc::default()))
        .spawn();
    e.0.memoria.add_endpoint_info(callado.endpoint().addr());
    let blobs = e.0.store.blobs();
    let primero = blobs.add_slice(b"contenido").temp_tag().await.unwrap();
    let h = primero.hash();
    let archivos = [
        Archivo {
            nombre: "a.bin".into(),
            tamano: 9,
            hash: h,
        },
        Archivo {
            nombre: "b.bin".into(),
            tamano: 1,
            hash: Hash::new(b"no llega"),
        },
    ];
    let g = Grupo {
        miembros: vec![e.clave(), SecretKey::generate().public()],
        yo: 0,
        descartados: Mutex::default(),
        negados: Mutex::default(),
    };
    let destino = c.0.join("destino");
    let cancelar = CancellationToken::new();
    let elegidos: Vec<&Archivo> = archivos.iter().collect();
    let bajada = e.bajar(
        1,
        callado.endpoint().id(),
        &elegidos,
        &destino,
        Some(&g),
        &cancelar,
    );
    tokio::pin!(bajada);
    let limpiezas = async {
        while !destino.join("a.bin").exists() || !reservas(&e, h).await.is_empty() {
            tokio::time::sleep(Duration::from_millis(10)).await;
        }
        drop(primero);
        // Un blob sin etiquetas hace de testigo: cuando la limpieza se lo lleva, ya pasó por el primero.
        let testigo = blobs.add_slice(b"testigo").temp_tag().await.unwrap().hash();
        while e
            .0
            .store
            .remote()
            .local(testigo)
            .await
            .unwrap()
            .is_complete()
        {
            tokio::time::sleep(Duration::from_millis(10)).await;
        }
    };
    tokio::select! {
        r = &mut bajada => panic!("la bajada terminó: {r:?}"),
        r = tokio::time::timeout(Duration::from_secs(10), limpiezas) => r.unwrap(),
    }
    assert!(e.0.store.remote().local(h).await.unwrap().is_complete());
    cancelar.cancel();
    assert_eq!(bajada.await, Err("cancelado"));
    e.cerrar().await;
    callado.shutdown().await.unwrap();
}

#[tokio::test]
async fn una_direccion_de_grupo_dura_mientras_alguna_recepcion_la_use() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    let m = EndpointAddr::new(SecretKey::generate().public())
        .with_ip_addr("127.0.0.1:9".parse().unwrap());
    assert!(e.apuntar_direccion(m.clone()));
    assert!(e.apuntar_direccion(m.clone()));
    e.soltar_direccion(m.id);
    assert!(e.0.memoria.get_endpoint_info(m.id).is_some());
    e.soltar_direccion(m.id);
    assert!(e.0.memoria.get_endpoint_info(m.id).is_none());
    // La que ya se conocía por otra vía no es del grupo: ni se apunta ni se olvida. La propia, tampoco.
    e.0.memoria.add_endpoint_info(m.clone());
    assert!(!e.apuntar_direccion(m.clone()));
    assert!(!e.apuntar_direccion(EndpointAddr::new(e.clave())));
    e.cerrar().await;
}

/// Necesita `--features prueba`, por el relé local.
#[cfg(feature = "prueba")]
#[tokio::test]
async fn con_solo_rele_no_se_apunta_ninguna_direccion_del_grupo() {
    let c = Carpeta::nueva();
    let (_mapa, url, _servidor) = iroh::test_utils::run_relay_server().await.unwrap();
    let e = Equipo::abrir(Config {
        rele: Rele::Url(url),
        solo_rele: true,
        inseguro: true,
        ..config(&c, "e")
    })
    .await
    .unwrap();
    let ajeno: RelayUrl = "https://rele-ajeno.invalid".parse().unwrap();
    let x = EndpointAddr::new(SecretKey::generate().public()).with_relay_url(ajeno);
    assert!(!e.apuntar_direccion(x.clone()));
    assert!(e.0.memoria.get_endpoint_info(x.id).is_none());
    e.cerrar().await;
}

#[test]
fn alias_de_par_se_limpia() {
    assert_eq!(
        alias_limpio("Portátil de Ana\nHuella: sol casa").as_deref(),
        Some("Portátil de AnaHuella: sol casa")
    );
    assert_eq!(alias_limpio("  Ana\u{202E} ").as_deref(), Some("Ana"));
    assert_eq!(alias_limpio("   \t\u{200B}"), None);
    assert_eq!(alias_limpio(&"a".repeat(300)).unwrap().chars().count(), 64);
    let h = "0".repeat(64);
    let oferta = |alias: &str| json!({"type": "oferta", "version": 1, "alias": alias, "archivos": [{"nombre": "a.txt", "tamano": 1, "hash": h}]});
    assert!(leer_oferta(&oferta("   ")).is_none());
    assert_eq!(
        leer_oferta(&oferta("Ana\nHuella: x")).unwrap().0,
        "AnaHuella: x"
    );
}

#[tokio::test]
async fn un_alias_propio_solo_de_invisibles_no_abre() {
    let c = Carpeta::nueva();
    let r = Equipo::abrir(Config {
        alias: "\u{200B}\u{FEFF}".into(),
        ..config(&c, "e")
    })
    .await;
    assert_eq!(r.err().unwrap().0, "invalid-parameters");
}

#[test]
fn reanudar_no_vuelve_a_pedir_el_espacio_de_lo_ya_bajado() {
    const G: u64 = 1 << 30;
    let margen = 20 * G / 64 + (256 << 20);
    assert_eq!(
        hace_falta(20 * G, 18 * G, true),
        (22 * G + margen, 2 * G + margen)
    );
    assert_eq!(
        hace_falta(20 * G, 0, true),
        (40 * G + margen, 20 * G + margen)
    );
    assert_eq!(hace_falta(20 * G, 18 * G, false), (20 * G, 2 * G + margen));
}

#[tokio::test]
async fn publica_en_rutas_de_mas_de_260_caracteres() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    let tag = e.0.store.blobs().add_slice(b"contenido").await.unwrap();
    let a = Archivo {
        nombre: format!("{0}/{0}/{0}/a.txt", "x".repeat(100)),
        tamano: 9,
        hash: tag.hash,
    };
    let destino = c.0.join("destino");
    let mut rutas = Vec::new();
    // La segunda vez lo encuentra ya publicado.
    for _ in 0..2 {
        let cancelar = CancellationToken::new();
        let r = e
            .bajar(1, e.clave(), &[&a], &destino, None, &cancelar)
            .await;
        rutas.push(r.unwrap().remove(0));
    }
    assert!(rutas[0].chars().count() > 260);
    assert_eq!(std::fs::read(&rutas[0]).unwrap(), b"contenido");
    assert_eq!(rutas[0], rutas[1]);
    e.cerrar().await;
}

#[tokio::test]
async fn aceptar_deja_margen_de_espacio() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    let libre = fs4::available_space(&c.0).unwrap();
    // Almacén y destino en el mismo volumen: hace falta el doble. Justo al límite no queda margen.
    let _rx = pendiente(&e, 1, libre / 2);
    assert_eq!(
        e.responder(1, vec![0], Some(c.0.join("destino")))
            .unwrap_err()
            .0,
        "espacio"
    );
    e.cerrar().await;
}

#[tokio::test]
async fn recibir_no_pasa_del_marco_local() {
    let c = Carpeta::nueva();
    let e = equipo(&c, "e", Duration::from_secs(10)).await;
    for _ in 0..2 {
        let grande = json!({"type": "cercano", "relleno": "a".repeat(600 * 1024)});
        e.0.eventos.lock().unwrap().cola.push_back(grande);
    }
    let n = Notify::new();
    for _ in 0..2 {
        assert_eq!(e.recibir(Duration::from_millis(10), &n).await.len(), 1);
    }
    // Un `fin` con más rutas de las que caben sale con las primeras.
    let rutas = recortar_rutas(vec![format!("C:\\destino\\{}", "x".repeat(1000)); 4096]);
    assert!(!rutas.is_empty() && rutas.len() < 4096);
    let lote = json!({"eventos": [{"type": "fin", "id": 1, "ok": true, "rutas": rutas}]});
    assert!(serde_json::to_vec(&lote).unwrap().len() < marco::MAX_LOCAL - 1024);
    e.cerrar().await;
}
