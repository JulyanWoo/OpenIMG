# Revisión técnica de OpenIMG

La restauración se completa cuando OpenIMG registra una imagen legible. El original y el resultado siguen visibles en el comparador. El usuario puede guardar una copia o iniciar otro intento independiente para el mismo original. Barrier 3 queda disponible como diagnóstico de ingeniería mediante `--validate`. La preparación del original mantiene las comprobaciones que determinan si se puede generar un prompt.

## Hallazgos y prioridades

| Prioridad | Área | Evidencia y trabajo pendiente |
| --- | --- | --- |
| Alta | Dependencia de ChatGPT web | Los adaptadores de adjunto, conversación y descarga eligen elementos por estructura, etiquetas y atributos. Un cambio del proveedor puede dejar un trabajo detenido aunque la conexión y la sesión funcionen. Mantener fixtures por variante, distinguir carga, falta de sesión, cuota y cambios de interfaz, y registrar la etapa fallida junto al ID local. |
| Alta | Recuperación de envíos inciertos | SQLite conserva la reserva antes del clic y el chat confirmado después. Una interrupción entre ambos requiere intervención. La cola dispone de `confirm-link` para comprobar el prompt exacto. Conviene exponer esa recuperación en el escritorio para que el usuario pueda verificar la conversación desde el trabajo detenido. |
| Alta | Continuidad de lotes | El trabajador ejecuta un proceso por foto y el orquestador abre procesos para preparación, envío y recepción. Un trabajo pendiente pausa los siguientes y preserva el orden. Añadir una acción explícita para posponer un trabajo y continuar con los demás. Asegurar que los bloqueos de sesión y los envíos inciertos sigan visibles al retomar. |
| Alta | Copias de salida | El resultado interno se registra antes de guardar en la carpeta elegida. Un volumen desconectado deja la imagen recuperable, pero la cola automática posterior omite el trabajo terminado. Registrar un estado de copia independiente con el motivo y permitir reintentar solo la copia. |
| Media | Rendimiento con catálogos grandes | La pantalla consulta la lista completa durante el trabajo, renderiza filas dentro del scroll y crea una tarea de miniatura por cambio de selección. Medir latencia de selección, memoria y CPU con 1.000 y 10.000 fotos antes de cambiar el almacenamiento. Priorizar filas virtualizadas, consulta incremental y una cola de miniaturas con límite. |
| Media | Cancelación | Pausar detiene el inicio de nuevos trabajos y cierra el panel del trabajo actual. El análisis local o la copia ya iniciados pueden terminar. Mostrar cuál etapa está cerrándose y distinguir pausa inmediata de cancelación al terminar una operación. |
| Media | Entrada y formatos | La importación por carpeta examina el nivel seleccionado y filtra por extensión. El registro de resultados inspecciona el contenido real y admite PNG, JPEG y WebP. Mostrar un resumen por formato, errores de lectura y exclusiones para que el usuario pueda corregir una carpeta sin importarla a ciegas. |
| Media | Almacenamiento local | Los reintentos preservan archivos y conversaciones, así que el almacenamiento crece con cada lote. Separar los archivos temporales, los resultados utilizados y el perfil de navegador. Incorporar un inventario y una acción explícita para limpiar resultados que el usuario ya haya respaldado. |
| Media | Usabilidad de la cola | El comparador y el cajón de ChatGPT comparten el ancho de la ventana. Con muchos trabajos, los estados son visibles por fila y localizarlos requiere recorrer la lista. Añadir filtros por estado y búsqueda por nombre, probar navegación por teclado y verificar el comportamiento con escalado de Windows de 125 % y 150 %. |
| Media | Distribución y diagnóstico | El empaquetador verifica DLL y modelos con hashes fijados. La salida del trabajador se recoge al terminar, por lo que el detalle de un bloqueo tarda en llegar a pantalla. Añadir un registro local resumido por etapa y comprobar el instalable en un Windows limpio con WebView2. |

Esta revisión es de código y comportamiento verificable mediante pruebas. Los puntos de rendimiento requieren mediciones con lotes representativos. El veredicto histórico de Barrier 3 se conserva en la base y los trabajos guardados con el estado interno `Validated` aparecen como resultados recibidos.

## Integridad y recuperación

### Cambios aplicados

- **Verificar y recuperar chat** abre la URL del trabajo reservado y compara el prompt con la conversación antes de vincularla. **Posponer foto** y **Devolver a la cola** conservan el estado de envío en SQLite.
- Los fallos de copia quedan registrados por foto. **Reintentar copia** reutiliza el resultado local y la carpeta de salida elegida.
- La cola virtualiza las filas visibles y actualiza por ID durante el lote. Incluye filtros por estado y búsqueda por nombre. Las miniaturas admiten hasta dos decodificaciones a la vez, una por lado del comparador.
- **Pausar ahora** cierra el panel y detiene el inicio de más trabajos. **Pausar al terminar esta foto** espera que acabe el trabajo activo.
- La importación muestra cantidades por formato, archivos excluidos y problemas de lectura. El inventario de almacenamiento muestra el número y tamaño de los archivos internos. **Liberar copia interna** requiere confirmar la operación y verifica que exista un respaldo externo con el mismo SHA-256.
- **Registro de etapas** conserva hora UTC, etapa y estado por ID local. El registro se limita a las 1.000 anotaciones más recientes.

### Verificaciones pendientes

La validación en un Windows limpio y la inspección interactiva del escritorio con teclado y escalado de 125 % y 150 % requieren un entorno interactivo adecuado. El adaptador de ChatGPT web permanece como proveedor de Restaurar.

### Medición local

Se usaron bases sintéticas y el Release de Windows. Las consultas son medianas de 40 ejecuciones en SQLite. Memoria y CPU se tomaron en una muestra de arranque y dos segundos de reposo, sin inferencia ni ChatGPT.

| Fotos | Leer toda la cola | Leer la foto activa | Pico de memoria del proceso | CPU acumulada en la muestra |
| --- | ---: | ---: | ---: | ---: |
| 1.000 | 2,079 ms | 0,129 ms | 98,2 MiB | 594 ms |
| 10.000 | 18,209 ms | 0,080 ms | 100 MiB | 531 ms |

Estas cifras miden la consulta activa y el arranque local. Falta medir la latencia de interacción con originales grandes y con el panel de ChatGPT abierto.

### Invariantes

- La cola registra la reserva antes del envío y conserva el SHA-256 del original y del resultado. La exportación usa un archivo temporal y lo mueve al destino sin sobrescribir. Para comprobar copias y reintentos, incluir en las pruebas destinos desconectados, archivos modificados y reinicios entre recepción y exportación.
- WebView2 reutiliza el perfil local para ChatGPT. Las fotos que el usuario inicia desde Restaurar salen hacia ese proveedor. Los nuevos módulos deben operar localmente con sus propios archivos y conservar ese límite. La telemetría de diagnóstico puede usar etapa, estado y duración sin copiar nombres de archivos, prompts ni identificadores de conversación.
- El historial importado sigue siendo de consulta. Para distribuir actualizaciones, verificar con una copia de la base actual que se conservan los resultados previos, las rutas y las reservas pendientes.

## Integración de las otras herramientas

La navegación del escritorio está en `rust/src/desktop/navigation.rs`. Restaurar, Historial y Ajustes siguen conectados. Metadata Cleaner y Furniture Sorter tienen un lugar reservado en la navegación. Para activar cada uno se añade su vista y se conecta su acción al servicio correspondiente.

- **Metadata Cleaner.** El proyecto ya expone `Detector::analyze_path`, `MetadataCleaner::clean` y `Verifier::process_and_verify`. Integrar esos servicios y construir la vista con el egui del host. Su aplicación de escritorio usa egui/eframe 0.29 y OpenIMG usa 0.37, así que conviene aislar el motor de la GUI antes de añadir la dependencia al workspace. Verificar por separado lectura, copia limpia, conservación del original y resultado de la verificación.
- **Furniture Sorter.** El proyecto ya expone escaneo, agrupación y `organizer::organize_groups`. Coincide con OpenIMG en egui/eframe 0.37 y la versión fijada de `ort`. La integración debe revisar quién carga ONNX Runtime y resolver desde una sola ruta el empaquetado de sus DLL. Conservar la selección de modelos y la caché de agrupación como ajustes de Furniture Sorter.
- **Límite entre módulos.** Usar rutas de entrada y salida explícitas como interfaz entre herramientas. Cada módulo administra sus tareas, cancelación y almacenamiento. Mantener la cola, el perfil WebView2 y las reservas de envío dentro de Restaurar. Las fotos generadas pueden seleccionarse después como entrada de otra herramienta cuando el usuario lo decida.
- **Orden de incorporación.** Primero separar y probar el motor de Metadata Cleaner. Después conectar su vista al menú y validar copia y salida. A continuación integrar Furniture Sorter y verificar la carga conjunta con los dos modelos correspondientes. En ambos casos probar la navegación mientras una tarea larga sigue en curso para que la interfaz mantenga visible su progreso.
