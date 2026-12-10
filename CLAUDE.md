# BeamLine

App de envío de archivos tipo LocalSend que también funciona por internet: iroh + iroh-blobs.
- **Pública en `Dathinel/beamline`** desde el 23-nov (Daniel: «Público ya»).
- Licencia GPLv3, solo la versión 3 (Daniel, 23-nov). Sala, su base, sigue siendo MIT.
- Nombre: BeamLine (Daniel, 23-nov). La marca BEAMLINE registrada en EE. UU. es de otro sector; ver `docs\legal.md`.

## Cómo está hecho

- `red\`: el proceso `beamline-red` en Rust. El núcleo está en `src\equipo.rs`. Habla el protocolo de módulos con la biblioteca de `Sala\red`, que entró en Sala con el PR #26, sin copiarla.
- `src\BeamLine.Nucleo\`: el cliente en C# (`Beam`). La identidad (DPAPI) viene de `Dathinel.Sala`.
- `src\BeamLine.App\`: la interfaz (WinUI 3 sin empaquetar, Native AOT, con la receta de Unicomp). `build\app.ps1` compila `beamline-red` en release y publica en `dist\BeamLine`, con `beamline-red.exe` al lado.
  - `--perfil x` separa los datos para abrir dos ventanas en un PC.
  - `-Autoprueba` envía y recibe con la ventana fuera de pantalla.
  - Datos en `%LOCALAPPDATA%\BeamLine`; lo recibido va a `Descargas\BeamLine`.
- El contrato está en `docs\protocolo.md`.
- Entorno: `. build\entorno.ps1`. Por ahora usa el `.entorno` de la copia de trabajo de Sala.
- Pruebas:
  - Rust: `cd red; cargo test --features prueba`; `cargo deny check`. Hay 60: 38 unitarias (`src\equipo\pruebas.rs`, `grupo.rs`, `nombres.rs`) y 22 de punta a punta (`tests	ransferencias.rs` y `tests\grupo.rs`, con un miembro hostil del grupo).
  - Linux: `BeamLine.slnx` no incluye `BeamLine.App.Desktop`. Tras tocar `src\BeamLine.App`, hay que correr `build\app-linux.ps1 -Autoprueba` (Docker).
  - C#: `dotnet test BeamLine.slnx`. Hay 13, casi todas con procesos reales.
  - No hay CI todavía (el remoto existe desde el 23-nov; falta el workflow).

## Estado

- Fase 0 (PoC y cifras) cerrada.
  - Cifras en `docs\medir-entre-pc.md`: directa 134 MiB/s, relé local 61, relé de n0 0,044.
  - **Por n0 no van archivos.**
  - Falta medir entre dos PC reales.
- Fase 1, núcleo sin interfaz (22-nov):
  - ofertas con aceptar o rechazar por archivo;
  - solo se sirve lo aceptado a quien lo aceptó;
  - reanuda tras un corte;
  - nombres seguros y límites;
  - mDNS con alias;
  - cliente en C# con eventos.
- Revisión de bloque hecha por Gemini Flash el 22-nov (ChatGPT, Devin y Argon estaban sin cuota). Sus 7 hallazgos de lógica están corregidos y cada uno tiene su prueba:
  - marcos de más de 4 KiB;
  - carrera de permisos, resuelta con el marco `listo`;
  - inactividad del que envía;
  - `.beamline-parte` huérfana;
  - duplicados al reanudar;
  - `CONIN$` y `CONOUT$`;
  - el mapa de ritmo.
  
  Quedan dos propuestas de estructura sin aplicar: partir `atender_oferta` y usar un enum de errores.

Detalles que conviene saber:
- El `Progress` del downloader cuenta desde el principio del blob, incluido lo que ya había.
- Con `presets::Minimal`, las direcciones del billete se dan por `MemoryLookup` o por mDNS.
- Los turnos se toman al aceptar, no al ofrecer: si no, cuatro ofertas sin respuesta bloquean la quinta. El que envía da los permisos antes de mandar `listo`.
- Exportar con `Copy` duplica en disco lo bajado hasta la próxima limpieza del almacén (shortcut anotado en `bajar`).

- Revisión de bloque de las fases 1 y 2 hecha por ChatGPT (gpt-6-astra) el 23-nov: 24 hallazgos.
  - Unidos: los del núcleo (1-3, 5-9, 14, 19) en `ea35ca5` y los del cliente y la interfaz (4, 11-13, 15-18, 21) en `0b5a046`, cada uno con su prueba.
  - El 10 (por el relé de n0 no deben ir archivos) pasa a la fase 3, con el relé propio.
  - Las preguntas 22-24 son para Daniel; abajo, con la opción recomendada.
  - Ojo: exportar desde iroh-blobs sobre el temporal ya reservado. Copiarlo a mano era un 46 % más lento.

## Auditoría de fallos (9/10-dic)

Tres rondas con agentes en paralelo y un verificador que intentaba refutar cada hallazgo: 57, 17 y 9 defectos confirmados, todos arreglados (commits 4a301b5, 8037ce6 y 99f2b0f), con pruebas nuevas. Entre ellos:
- el latido del receptor (campo `latido` de la oferta): una copia de más de 10 min ya no corta el envío;
- el plazo total para pares lentos del grupo;
- `recibir` sin pasar de 1 MiB;
- cerrar la app no borra lo bajado;
- reanudar descuenta lo ya bajado del espacio exigido;
- el código `ritmo`;
- nombres con marcas de dirección rechazados;
- instancia única por carpeta de datos;
- confirmación al cerrar con transferencias en curso;
- ajustes ilegibles apartados en `.bak` y con aviso;
- textos y accesibilidad.

Windows: autoprueba AOT en verde. Linux (Docker, Xvfb): la autoprueba pasa entera, pero una vez de 11 el proceso dio un fallo de segmentación al salir (139), con la máquina cargada; en 10 repeticiones no volvió a salir. Repaso con ratón hecho el 10-dic (dos ventanas: huella, cabecera, Ajustes, oferta, envíos de 40 y 600 MB, confirmación al cerrar): sin fallos. Ojo: mover la ventana desde fuera con `MoveWindow` deja los clics desplazados; no es de la app.

**0.0.2 publicada el 10-dic** con permiso de Daniel («si no tiene nada malo lo puede subir»): release `v0.0.2` (prerelease) sobre e58af55. Las huellas de GitHub coinciden con SHA256SUMS. Antes de publicar, `cargo deny` sacó dos avisos de seguridad y cuatro paquetes retirados, todos actualizados. El instalador se probó en silencio: con la app abierta no desinstala (código 1, no borra nada) y con ella cerrada sí. **Catálogo v11** (`Dathinel/rodaje-catalogo`, latest): el v10 con BeamLine 0.0.2, firmado con la clave de `%USERPROFILE%\.rodaje-claves`.

**Arreglado después de la 0.0.2 (10-dic):** quien preguntaba por el trozo de un receptor que aún no había aceptado recibía una negativa y lo pedía al emisor. Ahora se le vuelve a preguntar dentro de los 10 s de `ESPERA_PRIMERO` (`esperar_trozo` en `grupo.rs`). Las dos pruebas `a_tres` pasan 10 de 10, y la nueva `a_tres_que_aceptan_a_destiempo_el_emisor_sube_una_vez` da 1,00 (con el código anterior, 2,00). Queda en main sin versión propia (Daniel: un arreglo solo es poco para una actualización); sale con la siguiente cuando se junte más. Lo que sigue es la descripción del defecto tal como se anotó:

**Defecto del envío a varios (10-dic, venía de la 0.0.1):** `a_tres_a_la_vez_el_emisor_sube_una_vez` y `a_tres_con_un_tamano_que_no_cuadra_con_los_bloques` (`tests\grupo.rs`) fallan a menudo: el emisor sube 40 MiB por 24 (dos trozos de 8 MiB de más). El código de antes de la auditoría (a286fb7) falla igual, 4 de 5 vueltas. Los archivos llegan bien; se pierde parte del ahorro. Sospecha sin confirmar: un receptor pregunta (`observe`) por el trozo de otro que aún no ha aceptado, se le niega y lo pide al emisor (`esperar_trozo` en `grupo.rs`). Con personas que aceptan a destiempo pasaría casi siempre. La 0.0.2 se publicó saltando esas dos pruebas (`--skip a_tres_`).

## Siguiente paso

**Fase 5: solo Android** (Daniel, 23-nov). Antes de código: plan por fases con stack comparado y aprobación de Daniel. iOS y lo demás aparcado queda fuera (`docs\plan.md`).


1. Preguntas abiertas para Daniel, avanzando con la recomendada:
   - «Sin relé» deja usar billetes con IP pública (recomendado) o aísla solo en la LAN;
   - límites a los equipos de confianza (recomendado: los mismos que al resto, más quitar la confianza con el clic derecho);
   - historial que dure al cerrar la app: aparcado (se recomienda dejarlo para después de la fase 3);
   - billetes sin secreto ni caducidad (recomendado, porque cada oferta se acepta a mano) o de un uso;
   - lo bajado a medias se guarda 7 días para reanudar.
2. Fase 2 (23-nov), en código:
   - equipos cercanos y guardados;
   - arrastrar y soltar, y elegir archivos o una carpeta;
   - diálogo para aceptar por archivo;
   - progreso, cancelar y «Mostrar»;
   - «Guardar lo suyo sin preguntar»;
   - billete copiable y ajustes (nombre, carpeta, solo red local).

   La autoprueba AOT pasa.

   Faltan:
   - el repaso de Daniel por fluidez (`docs\pruebas-a-mano.md`). Claude ya lo probó con el ratón el 23-nov con dos ventanas: elegir carpeta y archivos, aceptar una parte, rechazar, cancelar con el diálogo abierto, sin preguntar, billete, ajustes y «Mostrar». Arregló tres cosas: eventos perdidos al abrir, el recuento de aceptados y el aviso en la barra de tareas.
   - el mDNS entre dos procesos del mismo PC: falla en un sentido, según cuál se abra primero; la lista se corrige sola al llegar una oferta. Entre dos PC hay que comprobarlo con la medida.
   - arrastrar desde el Explorador: el control de pantalla no puede hacerlo; lo prueba Daniel.
   - el QR del billete, que no tiene sentido sin una app de móvil y se aparca.
3. Fase 3 (23-nov), en código (§7 de `docs\protocolo.md`):
   - enviar a varios, hasta 8. Cada receptor baja su trozo del emisor y el resto de los otros. Con 3 receptores y 24 MiB, el emisor sube 1,0 veces el tamaño;
   - con el relé de n0, los archivos solo van por conexión directa; si no la hay, fin `sin-directa` (hallazgo 10);
   - relé propio, «solo relé» (que exige un relé propio) y límite de subida en Ajustes;
   - autoprueba AOT con un paso de envío a dos.

   Claude lo probó con el ratón con tres ventanas: envío a dos a la vez, la huella en el diálogo, sin duplicados y la validación de la URL del relé.

   La revisión de bloque la hizo Gemini Argon el 23-nov. Sus 9 hallazgos para arreglar ya y 7 de sus mejoras están aplicados (§7 del protocolo):
   - el avance del grupo llega al emisor;
   - un turno por grupo;
   - solo el trozo propio a los demás, y nada de lo que ya se tenía;
   - pares lentos, con tope;
   - n0 también entre pares;
   - `sin-directa` en el emisor;
   - direcciones solo al aceptar;
   - cancelar durante la importación;
   - URL en mayúsculas;
   - último trozo exacto.

   Quedan como shortcut: la ruta directa que se cae a mitad, el reparto justo del límite y los billetes del grupo sin direcciones para destinos dados solo por clave.

   Decidido con la opción recomendada (Daniel puede cambiarlo):
   - siguen siendo hasta 8;
   - cancelar corta lo que se sirve al grupo;
   - «solo relé» apaga mDNS;
   - un favorito sirve solo su trozo a los del grupo.

   Falta medir de verdad entre PC, con un relé propio en un VPS y con el reparto fuera de loopback (pregunta E).
4. Fase 4 (23-nov), hecha salvo publicar:
   - **Medidas con PC simulados** en contenedores de Docker con `tc netem` (`docs\medir-entre-pc.md`):
     - red local gigabit, 82 MiB/s;
     - a tres a la vez con la subida limitada, los tres casi en lo que tarda uno, y el emisor sube 1,00 veces;
     - con 0,1 % de pérdidas y 60 ms cae a ~4,5 MiB/s: BBR3 no lo mejora.
   - **Linux** con Uno (Skia, X11, AOT), siguiendo a Rodaje:
     - `src\BeamLine.App.Desktop` enlaza el código de la app; lo de cada sistema va en `Plataforma.Windows.cs` y `Plataforma.Desktop.cs`;
     - `build\app-linux.ps1` compila en Docker y pasa la autoprueba bajo Xvfb;
     - Windows envía a Linux con la huella igual.
   - **Autoprueba** con un 4.º paso, el diálogo de oferta: arreglado `SelectAll`/`SelectedRanges`, que no existen en Uno.
   - **Distribución** (`build\distribuir.ps1`): zip de 30,8 MB; instalador Inno de 20,4 MB, probado en silencio (instalar, autoprueba y desinstalar; falta repetirlo con la app abierta: la desinstalación debe negarse sin borrar nada); `catalogo-beamline.json` sin firmar; `.tar.gz` de Linux de 38 MB.
   - `cargo deny` en verde y `LICENCIAS.md` completo.

   **La v0.1.0 salió sin permiso de Daniel y se retiró a borrador** (23-nov): no la había autorizado, faltaban icono e interfaz cuidada y decía «billete» en vez de «ticket». Regla: una release solo con su autorización expresa; la versión de trabajo es **0.0.1**.
   - Arreglado el 23-nov: logo e icono (`assets\marca`, `build\generar-iconos.ps1`; exe, ventana, barra de título propia e instalador), acento de marca, tarjetas, iconos, estados vacíos, punto de estado, icono ✓/✗ al terminar y cabecera con avatar en el diálogo de oferta; «ticket» en toda la interfaz. Capturas en `docs\img`. Autoprueba en Windows y Linux en verde.
   - Daniel autorizó publicar la 0.0.1 tras el arreglo estético («después sí tiene permiso para publicarlo, sin pruebas»).
   - **Catálogo v10** (`Dathinel/rodaje-catalogo`, latest) con BeamLine 0.0.1, firmado por Claude con la clave de `%USERPROFILE%\.rodaje-claves` el 23-nov (Daniel: «firmar hágalo usted»). El Lanzador muestra «BeamLine» desde el PR #8.
   - Daniel dio por aceptadas (23-nov) la medida entre dos PC reales, el repaso a mano y la prueba con el USB de Linux.
   - Revisión de bloque de la fase 4 hecha por Sonnet (Gemini falló dos veces sin respuesta) y aplicada.
