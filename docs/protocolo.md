# Protocolo de BeamLine

Hay dos procesos en cada equipo:
- la app (C#);
- `beamline-red` (Rust, iroh + iroh-blobs).

Entre los dos se usa el protocolo de módulos v1 de Rodaje y Sala: named pipe, JSON con marco, `--rodaje-pipe`. Este proceso lo reutiliza como biblioteca de `Sala/red` (`dathinel_red::modulo`). Un proceso es un equipo.

## 1. Llamadas de la app al proceso

| Función | Parámetros | Resultado |
|---|---|---|
| `abrir` | `identidad` (64 hex, clave **privada**), `alias` (1–64 caracteres; no vale el que quedaría vacío al limpiarlo como en §3), `almacen` (carpeta absoluta del almacén de iroh-blobs), `red` `{rele: "n0"\|"ninguno"\|URL https, soloRele, mdns, limiteSubida?}` (`soloRele` solo con un relé propio; `limiteSubida` en bytes por segundo), `tamanoMax`? (bytes que acepta por oferta; por defecto 1 TiB) | `clave` (pública, 64 hex), `billete` |
| `ofrecer` | `a`: clave de un equipo cercano o billete, o una lista de 1 a 8 de ellos (§7); `archivos`: lista (1–4096) de `{ruta, nombre}`, donde `ruta` es el archivo local absoluto y `nombre` la ruta relativa que verá el otro con `/` (la app expande las carpetas) | `envio` (u64), o `envios` (uno por destino, en el orden de `a`) si `a` es una lista. Saca las huellas una vez, conecta y ofrece en segundo plano; el resto llega por eventos |
| `responder` | `oferta` (u64), `aceptar` (índices de `archivos`; vacío o ausente = rechazar), `destino` (carpeta absoluta) | — Comprueba el espacio libre (`espacio`; el doble si el almacén está en el mismo volumen que `destino`, porque hasta la próxima limpieza hay dos copias; en el volumen del almacén, además, un margen de 1/64 de lo aceptado más 256 MiB) y empieza a bajar. Lo ya bajado de una reanudación se descuenta de lo que queda por bajar, no de la copia al destino; se mide al llegar la oferta. Descuenta también el espacio comprometido por las otras aceptaciones |
| `cancelar` | `id` (un envío o una oferta recibida) | — Si la oferta aún no tiene respuesta, la rechaza |
| `recibir` | `esperaMs` (hasta 30 000) | `eventos`: lista. Llamada larga y cancelable. Cada resultado lleva como mucho unos 900 KiB de eventos, y siempre al menos uno; el resto sale en la llamada siguiente (§5) |
| `estado` | — | `clave`, `alias`, `billete`, `cercanos` `[{clave, alias}]`, `releConectado`, `subidos` (bytes de datos servidos desde que se abrió) |
| `cerrar` | — | — Corta todo y cierra. No cuenta como cancelar: lo bajado a medias queda reservado para reanudar (§4) y el otro equipo ve `red` |

Errores de llamada: los códigos del protocolo (`invalid-parameters`, `busy`, …) más estos:
- `no-abierto` y `ya-abierto`;
- `billete-invalido`;
- `nombre-invalido`, cuyo mensaje nombra el archivo;
- `demasiado-grande` (demasiados archivos, o nombres que no caben en el marco de la oferta, §5);
- `espacio`;
- `desconocido` (una oferta o un envío que no existe);
- `disco`.

## 2. Eventos (por `recibir`)

| Evento | Campos | Cuándo |
|---|---|---|
| `cercano` | `clave`, `alias`, `visto` (sí o no) | Un equipo aparece o desaparece por mDNS |
| `oferta` | `oferta`, `de` (clave), `alias`, `archivos` `[{nombre, tamano}]`, `total` | Alguien quiere enviar. La app pregunta, o responde sola si el equipo es favorito |
| `oferta-retirada` | `oferta` | Quien envía canceló o se fue antes de la respuesta |
| `respuesta` | `envio`, `aceptados` (índices) | El otro respondió; vacío significa que rechazó |
| `avance` | `id`, `bytes`, `total` | Como mucho 4 por segundo y por transferencia, en los dos lados |
| `fin` | `id`, `ok`, `error`?, `rutas`? (solo en el que recibe) | Terminó un envío o una recepción aceptada. Hay un solo `fin` por id. Si las rutas no caben en un marco hacia la app, `rutas` lleva solo las primeras. Una oferta que el que recibe rechaza o deja caducar no da `fin` en su lado: ya lo sabe |

Los `error` de `fin` son estos:
- `rechazado`;
- `cancelado`;
- `sin-conexion`;
- `red`;
- `huella` (el archivo cambió mientras se enviaba y el otro cortó la descarga; lo dice el que envía, el que recibe ve `red`). Un rechazo, `ocupado`, `ritmo`, `version` o `sin-conexion` conservan su código aunque el archivo haya cambiado;
- `disco`;
- `ocupado` (el otro tiene demasiadas ofertas pendientes);
- `ritmo` (el otro ya recibió de este equipo 10 ofertas en el último minuto y no leyó esta, §5; solo en el que envía);
- `version`;
- `sin-directa` (con el relé de n0 no se consiguió conexión directa en 20 s: por ese relé no van archivos, §7).

## 3. Entre equipos

Cada equipo es un endpoint de iroh. Hay dos ALPN:
- `beamline/1`: las ofertas;
- el de iroh-blobs: los datos.

Todo viaja cifrado de extremo a extremo con QUIC y TLS 1.3, y la identidad de cada equipo es la clave de su conexión.

Una oferta va en un stream bidireccional con marcos JSON (`marco`, tope de 960 KiB):

1. El que envía manda `{"type":"oferta","version":1,"alias":…,"archivos":[{"nombre","tamano","hash"}],"latido":true}`. La 0.0.1 no manda `latido`.
2. Si acepta, el que recibe espera su turno de recepción y contesta `{"type":"respuesta","aceptados":[…]}`. Si rechaza, contesta con la lista vacía.
3. El que envía espera su turno de envío, da permiso a esas huellas y manda `{"type":"listo"}`. Antes de `listo` el otro no pide nada: si lo pidiera, se lo negarían.
4. El que recibe baja cada archivo aceptado por iroh-blobs, desde el que envía.
5. El que recibe manda `{"type":"fin","ok":…,"error"?}` y se cierra el stream.

**Latido.** Si la oferta trae `"latido": true`, el que recibe manda `{"type":"avance","bytes":n}` cada segundo desde `listo` hasta su `fin`: también mientras copia el archivo al destino o comprueba uno que ya tenía, que es cuando no pide bytes. Cualquier marco que llega reinicia la inactividad del que envía. Sin `latido` y fuera de un grupo (§7) no se manda, porque un emisor 0.0.1 lo toma por un error.
- shortcut: un receptor 0.0.1 fuera de un grupo no manda latido; con él, una copia final de más de 10 minutos se sigue cortando con `red`.
- shortcut: un receptor que mande latidos sin bajar nada retiene el turno de envío hasta que el usuario cancele.

Si el que envía no sirve ni un byte ni recibe ningún marco durante 10 minutos, da el envío por perdido (`red`) y suelta su turno. El receptor espera `listo` como máximo 10 minutos desde su respuesta; ese plazo incluye la espera del turno del emisor. También corta una descarga tras 10 minutos sin aumentar los bytes recibidos. En ambos casos emite `fin` con `red` y libera su turno y el espacio comprometido. Mientras espera la respuesta no ocupa turno, y si el otro desaparece, lo detecta el tiempo de inactividad de QUIC.

Quien envía cancela cerrando el stream, y el que recibe ve `oferta-retirada` o `fin` `cancelado`.

El alias de otro equipo, venga de una oferta o de mDNS, llega a la app sin caracteres de control ni marcas de dirección de texto, sin espacios en los extremos y con 64 caracteres como mucho. Una oferta cuyo alias queda vacío se rechaza (marco inválido).

**Quién puede pedir datos.** El que envía solo sirve por iroh-blobs a la clave de un envío aceptado y en curso, y solo las huellas que esa clave aceptó. Lo controla el gancho `connected` y `get` de iroh-blobs. Cada pareja (par, huella) puede pertenecer a varios envíos: revocar uno conserva los demás y el progreso se registra en cada envío vigente. Nadie más puede bajar nada, aunque sepa una huella.

## 4. Archivos

- **El que envía** importa los archivos sin copiarlos (`TryReference`). La limpieza del almacén nunca borra esos archivos: solo borra los suyos internos. Si un archivo cambia mientras se envía, el que recibe lo detecta al verificar BLAKE3 por trozos y corta la descarga. El que envía ve que el archivo cambió (por tamaño o fecha) y termina con `huella`.
- **El que recibe** baja a su almacén con una reserva por archivo (`rx/<huella>/<segundos>`). Si se corta la red, la reserva queda y una oferta repetida reanuda desde lo bajado. Al completar o cancelar se borran todas las etiquetas `rx/<huella>/…`, incluidas las de intentos anteriores. Cerrar la app no es cancelar: las reservas quedan y la próxima oferta reanuda. Cada descarga activa mantiene además una protección temporal propia para no interferir con otras descargas del mismo blob. Las reservas de más de 7 días se borran al abrir y periódicamente, al ritmo de limpieza del almacén (por defecto cinco minutos). Si el progreso supera el tamaño ofrecido, se corta inmediatamente con `red` y se borran todas las reservas de esa huella.
- **Lo que ya llegó no se repite.** Si `destino/nombre` o uno de sus candidatos `nombre (2).ext`, `nombre (3).ext`, etc., ya existe con el mismo tamaño y la misma huella BLAKE3, ese archivo no se baja y su ruta va en `rutas`. Se buscan también candidatos posteriores a un hueco en la numeración. Pasa, por ejemplo, con una carpeta repetida tras un corte. La huella se calcula en un hilo aparte: mientras tanto se puede cancelar y el latido sigue saliendo.
- **Al terminar cada archivo:**
  1. se copia a un temporal exclusivo `.beamline-<id>-<secuencia>.beamline-parte`, creado con `create_new` en la carpeta final;
  2. se publica sin reemplazar el destino (movimiento exclusivo en Windows, también con rutas de más de 260 caracteres; enlace duro y borrado del temporal en otros sistemas); si el nombre apareció entre tanto, se vuelve a buscar uno libre;
  3. se sueltan todas las reservas de esa huella y la próxima limpieza lo borra del almacén.

  Fuera de Windows el volumen de destino debe admitir enlaces duros; si no los admite, la publicación falla con `disco`.

  Si algo falla antes del paso 2, solo se borra el temporal creado por esa recepción: también cuando se corta la conexión. Los temporales de más de 24 horas que dejó un proceso muerto se borran al recibir de nuevo en esa carpeta.

  Si el nombre ya existe, se usa `nombre (2).ext`, y así sucesivamente: nunca se pisa un archivo.
- **Rutas físicas:** antes de crear carpetas o escribir se rechazan enlaces simbólicos y reparse points desde el destino hacia abajo, y se comprueba que el padre canónico permanece dentro del destino canónico. Fallan con `disco`.
  - shortcut: se acepta la ventana TOCTOU si un atacante local sustituye componentes entre comprobación y escritura.
- **Espacio comprometido:** cada aceptación reserva globalmente el doble de los bytes seleccionados y lo descuenta del espacio disponible al admitir las siguientes. La reserva se conserva hasta terminar, fallar o cancelar; es conservadora entre volúmenes y mientras se escriben los datos. La aceptación y la retirada/caducidad se coordinan: si aceptar devuelve éxito, esa recepción siempre produce un `fin`.
- **Nombres válidos**, que se comprueban en los dos lados:
  - van en forma relativa, con `/` entre partes, de 1 a 1024 bytes en total y cada parte de 1 a 255;
  - no se admiten `.`, `..`, raíz, unidad, `:`, `\`, caracteres de control, `<>"|?*` ni marcas de dirección de texto (U+061C, U+200E, U+200F, U+202A a U+202E y U+2066 a U+2069), que disfrazan la extensión;
  - no se admiten nombres reservados de Windows (`CON`, `NUL`, `COM1`…, `CONIN$`, `CONOUT$`, `COM¹`…, también con extensión) ni partes terminadas en punto o espacio.

## 5. Límites

| Qué | Límite | Al pasarse |
|---|---|---|
| Archivos por oferta | 4096 | `demasiado-grande` |
| Marco de la oferta (nombres y grupo) | 960 KiB | `demasiado-grande` en `ofrecer`, antes de sacar las huellas |
| Resultado de `recibir` | Unos 900 KiB de eventos | El resto sale en la llamada siguiente |
| Tamaño de una oferta | `tamanoMax` del que recibe | Se rechaza sola (`fin` `rechazado` en el que envía) |
| Ofertas pendientes, incluidas las que aún leen su cuerpo | 4 en total y 2 por par; se comprueba antes de leer el cuerpo | `ocupado` |
| Ofertas por minuto y por clave | 10 | El que recibe cierra la conexión con el código 3, sin leer la oferta ni avisar a su app. El que envía termina con `fin` `ritmo`; un emisor 0.0.1 no mira ese código y da `red` o `sin-conexion` |
| Transferencias a la vez | 4 por lado | Las demás esperan turno (§3) |
| Envío sin avanzar ni señal de vida del otro (§3); recepción sin avanzar; receptor esperando `listo` | 10 minutos | `fin` `red` y liberación del turno |
| Tiempo sin respuesta | 10 minutos | El que recibe retira la oferta |

**Cola de eventos:** como máximo 4096 eventos, contando los espacios reservados para operaciones en curso. Antes de admitir una oferta entrante o un envío local se reservan dos posiciones para sus eventos obligatorios. Si no caben, se devuelve `ocupado` al par o `busy` a `ofrecer`, hasta que la app vacíe la cola con `recibir`. Con la capacidad agotada se descartan nuevos `avance` y `cercano` (el estado de cercanos sigue disponible por `estado`). Nunca se descartan `fin`, `oferta`, `respuesta` ni `oferta-retirada`.

## 6. Billete

Un billete es `beam1` seguido de base64url del JSON de la `EndpointAddr`, que lleva la clave, el relé y las direcciones. Sirve para enviar a un equipo que no está en la red local. No lleva ningún secreto: quien recibe acepta cada oferta, y los límites del §5 evitan que llenen el disco o la pantalla de ofertas.

## 7. Varios destinos, relé y límite de subida (fase 3)

**Envío a varios.** `ofrecer` con una lista en `a` abre un envío por destino, con los archivos importados una sola vez. La importación corre a la vez que los envíos: cancelar uno da su `fin` `cancelado` en el acto, y cancelarlos todos para también la importación. Si son dos o más, cada oferta lleva `grupo`: los billetes de todos los destinos, en el mismo orden para todos.
- El grupo ocupa **un solo turno** de envío: lo toma el primero que acepta y se suelta al acabar el último.
- El que recibe rechaza la oferta (marco inválido) si `grupo` no tiene de 2 a 8 billetes válidos y distintos, si no está él exactamente una vez o si está el que envía. Las direcciones del grupo solo se apuntan si acepta, y solo las de equipos que no conocía; se olvidan cuando deja de compartir la última recepción de grupo que las usa, salvo que entre tanto el usuario haya enviado algo a ese equipo. Con `soloRele` no se apunta ninguna, porque iroh conectaría al relé que dijera el emisor: a los miembros que no conocía ya no llega y sus trozos se los pide al emisor. Sigue sirviendo su trozo a los demás por su relé.
- Cada archivo de 4 MiB o más se parte en tantos trozos como receptores, alineados a bloques de 16 KiB; el último acaba en el último KiB del archivo. El receptor `k` baja el trozo `k` del emisor. Cada uno de los demás trozos se lo pregunta con `observe` al receptor que le toca y, en cuanto lo tiene entero, se lo pide a él. Se pasa al emisor si:
  - ese receptor se va después de contestar algo;
  - se niega a dar ese archivo con la conexión abierta: aceptó la oferta, pero no eligió ese archivo o ya lo tenía. Se pasa al emisor en el acto;
  - no tiene nada en 10 s. Un receptor que cierra la conexión, o que calla, antes de contestar nada aún no ha aceptado (los permisos llegan al aceptar): se le vuelve a preguntar cada 0,5 s dentro de esos mismos 10 s, contados desde que hay conexión. Así quien acepta primero no pide al emisor los trozos de los que aceptan unos segundos después (antes el emisor llegaba a subir el doble). Si rechazó, su trozo se pide al emisor a los 10 s, y en los demás archivos de esa recepción se le pregunta una sola vez, sin repreguntar, hasta que vuelva a contestar;
  - deja de avanzar 30 s (un aviso que no añade nada no cuenta);
  - no tiene el trozo entero en 5 minutos, la mitad de la inactividad del emisor;
  - sirve más despacio de 512 KiB/s (tope por trozo);
  - con el relé de n0, no se llega a él directo en 5 s.

  Un receptor al que no se pudo conectar, al que con el relé de n0 no se llegó directo en 5 s, o que no sirvió el trozo que decía tener, se descarta para los demás archivos de esa recepción: sus trozos se piden ya al emisor. No tener el trozo a tiempo no descarta.

  Al final se pide al emisor lo que falte, que normalmente es nada.
- **Qué sirve un receptor a los demás:** desde `listo`, solo **su trozo** (`get` con rangos dentro de él y `observe`) de las huellas que aceptó y que no tenía ya enteras antes. Así, quien sepa una huella no puede sacarla metiéndose en un grupo. Lo sigue haciendo 2 minutos después de terminar, con los blobs protegidos de la limpieza (también los de los archivos ya publicados mientras baja los siguientes); si cancela, deja de servir en el acto.
- **Avance:** en un grupo, el que recibe le manda siempre al emisor `{"type":"avance","bytes":n}` cada segundo por `beamline/1`, traiga o no `latido` la oferta (§3). El emisor lo usa para su barra, porque lo que él sirve directamente es solo un trozo, y como señal de vida.
- Medido en la prueba de 3 receptores con 24 MiB: el emisor sube 1,0 veces el tamaño y los receptores se sirven el resto entre ellos. Con 24 MiB + 777 bytes, igual y sin esperas.

**Relé.** Con el relé de n0 (`rele: "n0"`), el que recibe espera hasta 20 s a que la conexión con el emisor vaya por una ruta directa antes de pedir datos. Si no la hay, termina con `sin-directa` y el emisor ve el mismo código, porque por ese relé los archivos iban a 0,04 MiB/s (fase 0). Con un relé propio (URL https; el esquema puede venir en mayúsculas) los datos pueden ir por él, y `soloRele` obliga a que vayan siempre por él. Eso oculta la IP, y por eso con `soloRele` tampoco se anuncia el equipo por mDNS.
- shortcut: la ruta se mira al empezar, en la conexión de la oferta y en la de cada par del grupo. Si a mitad la ruta directa se cae, iroh vuelve al relé y no se detecta; tampoco el caso de un emisor que use el relé de n0 frente a un receptor con relé propio.

**Límite de subida.** Con `limiteSubida`, cada bloque de 16 KiB que sirve este equipo espera su turno en un solo ritmo para todo lo que sirve; al cerrar, las esperas se sueltan. Sin límite, ese gancho ni se activa.
- shortcut: el ritmo es común, sin reparto justo entre pares.
