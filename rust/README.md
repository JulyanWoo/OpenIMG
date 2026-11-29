# OpenIMG en Rust

OpenIMG Rust incluye una ventana de escritorio con `egui` y `eframe`, y usa `tao` y `wry` para alojar ChatGPT y las pruebas de WebView2.

## Abrir la aplicación

```powershell
cargo run --locked --manifest-path rust/Cargo.toml -- --desktop
```

En **Ajustes**, selecciona la carpeta del detector, la DLL de ONNX Runtime si las rutas guardadas no están disponibles. En **Restaurar** puedes añadir fotos, ejecutar la cola con GPT, continuar un chat, recibir y comparar un resultado, guardar una copia o iniciar otro intento. **Historial** abre la biblioteca importada de WPF y permite consultar y comparar intentos archivados. Los ajustes de la ventana se guardan en `%LOCALAPPDATA%\OpenIMG-Rust\desktop-settings.json`.

En **Añadir fotos → Desde una carpeta…**, OpenIMG importa las imágenes compatibles que están directamente en la carpeta. El comparador **Antes / Después** muestra el original seleccionado y el candidato cuando se captura o valida. **Elegir carpeta de salida** guarda el destino preferido. **Guardar automáticamente** escribe allí una copia del resultado al recibirlo. **Restaurar de nuevo** crea un intento independiente para la foto seleccionada.

## Prueba local de WebView2 en Windows

Con Rust para Windows MSVC, las herramientas de compilación de Visual Studio y WebView2 Runtime instalados, ejecutar desde la raíz del repositorio:

```powershell
cargo run --locked --manifest-path rust/Cargo.toml
```

La prueba arranca un proceso que abre WebView2 con un perfil temporal, guarda un punto de recuperación e introduce un PNG sintético en el control de adjuntos de una página local mediante `DataTransfer`. WebView2 descarga el PNG por su mecanismo nativo. Cuando ese proceso termina, el ejecutable se inicia de nuevo para leer el punto de recuperación y verificar la imagen en disco byte por byte. La recuperación se repite para comprobar que puede ejecutarse más de una vez. Cualquier fallo devuelve un código distinto de cero.

## Probar una restauración con ChatGPT

En **Restaurar**, **Restaurar con GPT** procesa las fotos de la cola en orden de importación, de una en una. Cada foto pasa por preparación, envío del original y su prompt, captura y registro del resultado. Las fotos con resultado se omiten y los originales que requieren revisión quedan señalados. Si una etapa de ChatGPT falla o el envío queda sin confirmar, la cola se pausa en esa foto. El panel derecho muestra la sesión. Puedes ocultarlo sin interrumpir el trabajo o usar **Pausar cola** para detenerlo y reanudar después.

Si ChatGPT solicita iniciar sesión para adjuntar fotos, pulsa **Abrir ChatGPT** e inicia sesión dentro del panel de OpenIMG. Cierra el panel y vuelve a pulsar **Restaurar con GPT**. OpenIMG reutiliza la sesión de WebView2 y retoma la primera foto pendiente.

Si ChatGPT ofrece dos respuestas, OpenIMG elige la primera. Si la respuesta tiene un carrusel de imágenes generadas, descarga la primera imagen del carrusel. La cola registra el archivo cuando comprueba que es una imagen legible.

```powershell
cargo run --locked --manifest-path rust/Cargo.toml -- --gpt
```

Inicia sesión en ChatGPT dentro de la ventana. Adjunta una foto desde el control de ChatGPT, solicita la restauración y descarga el resultado desde la conversación. Para probar la recuperación, cierra la ventana cuando la conversación ya tenga una dirección `/c/...` y vuelve a ejecutar el mismo comando. El ejecutable guarda la última dirección de conversación y vuelve a abrirla. El navegador conserva la sesión en `%LOCALAPPDATA%\OpenIMG-Rust\WebView2Profile-GPT`. Para abrir ChatGPT en su página principal con esa misma sesión, usa `--gpt-new`.

La prueba local de WebView2 verifica el adjunto, el envío único y la captura nativa de la descarga con un compositor sintético. La cola de **Restaurar** puede seguir la conversación y validar el candidato descargado. Queda pendiente comprobar ese recorrido en una sesión autenticada con una restauración real autorizada.

## Motor de restauración y biblioteca

El detector Rust utiliza el YOLO11n del checkout local. Comprueba el SHA-256 del modelo y conserva las 80 etiquetas, tensor RGB 640 × 640, cajas normalizadas, umbral de confianza de 0,25 y supresión por clase a IoU de 0,45. El empaquetador incluye el modelo del checkout según `LICENSING.md`.

Desde la raíz del repositorio, con las DLL nativas y el modelo instalados:

```powershell
$env:OPENIMG_OPENCV_DLL = 'D:\OpenIMG-Native\OpenCvSharpExtern.dll'
$ort = 'D:\OpenIMG-Native\onnxruntime.dll'
cargo run --locked --manifest-path rust/Cargo.toml -- --detect original.jpg models/detection $ort
cargo run --locked --manifest-path rust/Cargo.toml -- --prepare original.jpg models/detection $ort
cargo run --locked --manifest-path rust/Cargo.toml -- --validate original.jpg models/detection $ort candidato.png
```

`--prepare` devuelve JSON con el contrato y el prompt, o `NeedsReview` si falta evidencia local. Rust ejecuta YOLO, decide si el original puede pasar a restauración, agrupa regiones y redacta el prompt local `restoration-v4` de primer intento con el perfil fuerte por defecto. En `--validate`, Rust convierte el informe de métricas de OpenCV en evidencias de Barrier 3, aplica las reglas de severidad y calcula la decisión y su explicación. Conserva las evidencias que provienen directamente de las mediciones de OpenCV.

Rust prepara el contrato, analiza la fuente, registra y remuestrea el candidato, y valida geometría, regiones, componentes y calidad fotográfica. La ejecución usa la DLL nativa de OpenCV para las operaciones de imagen y ONNX Runtime para el detector.

Métricas y evaluaciones del flujo Rust:
- Las seis métricas de cambio de área y máscara (`changedAreaPercentage`, `furnitureChangedAreaPercentage`, `sceneCleanupAreaPercentage`, `sceneCleanupIntrusionPercentage`, `boundaryContinuityScore`, `largestChangedRegionPercentage`).
- SSIM global y con máscara del mueble (`structuralSimilarity`, `furnitureSsim`).
- Similitud de silueta (`silhouetteSimilarity`).
- Métricas multiescala de acuerdo tolerante de bordes (`edgeSimilarity`, `edgePrecision`, `edgeRecall`, `edgeF1`, `coarseEdgeF1`, `mediumEdgeF1`, `meanEdgeDistance`, `unexpectedEdgeRatio`, `missingEdgeRatio`, `unexpectedEdgePixelCount`, `missingEdgePixelCount`, `coarseUnexpectedEdgeRatio`, `mediumUnexpectedEdgeRatio`, `furnitureEdgePrecision`, `furnitureEdgeRecall`, `furnitureEdgeSimilarity`) utilizando la transformada de distancia 5×5 de Borgefors (L2 chamfer).
- Análisis de clústeres de bordes inesperados en 8-conectividad con filtrado de elementos removibles (`unexpectedEdgeClusterCount`, `largestUnexpectedEdgeClusterPixels`, `largestUnexpectedEdgeClusterRatio`).
- Núcleo de métricas globales de color en espacio CIELAB (`rawColorDifference`, `normalizedColorDistributionDifference`, `globalLightingNormalizedColorDifference`).
- Color estructural, diferencia sensible al material y conservación de acentos a partir de las regiones y los planos CIELAB.
- Límites y áreas de componentes conectados de bordes inesperados para el espacio negativo y las adiciones físicas.
- Medición de bordes nuevos en regiones protegidas por ausencia de herrajes y evaluación de neutralización o cambio de tono en superficies permanentes.
- **Análisis de calidad fotográfica por etapas:**
  - *Etapa 1 (Exposición, contraste y rango dinámico):* media de luminancia (`exposureBefore`, `exposureAfter`, `exposureShift`), desviación típica poblacional de luminancia para contraste local y global (`localContrastBefore`, `localContrastAfter`, `globalContrastBefore`, `globalContrastAfter`, `contrastGain`), y rango dinámico por percentiles 1-99 (`dynamicRangeBefore`, `dynamicRangeAfter`, `dynamicRangeGain`).
  - *Etapa 2 (Nitidez y ruido):* varianza del Laplaciano con apertura 3×3 y reflejo `BORDER_REFLECT_101` (`sharpnessBefore`, `sharpnessAfter`, `sharpnessGain`), y estimación de ruido por desviación típica residual de filtro de mediana 3×3 con `BORDER_REPLICATE` (`noiseEstimateBefore`, `noiseEstimateAfter`).
  - *Etapa 3 (Neblina y dominante cromática):* velo de canal oscuro con erosión rectangular separable 15×15 (`hazeMetricBefore`, `hazeMetricAfter`, `hazeReduction`), distancia CIELAB euclidiana a neutral 128,128 (`colorCastMetricBefore`, `colorCastMetricAfter`, `colorCastReduction`), y desplazamiento de balance de blancos (`whiteBalanceShift`).
  - *Clasificación de defectos y ganancias fotográficas:* evaluación de defectos medibles en la fuente (`sourceHasMeasurableDefects`, `sourceColorCastDetected`, `sourceHazeRegressedPossible`), actualización de `photographicEdgeEnhancementDetected`, y reevaluación nativa de mejora fotográfica (`assess_photographic_improvement` con umbral near-identical `0.995`, Insufficient/Moderate/Strong) conectada con la evidencia `InsufficientPhotographicImprovement` y el veredicto final.
  - Reproducción exacta del redondeo Banker's rounding (`MidpointRounding.ToEven`) de C# para garantizar paridad matemática a 4 y 2 decimales sin diferencias de redondeo flotante.

### Regresión histórica de Barrier 3

La suite Rust reproduce seis decisiones verificadas contra la referencia de
OpenIMG. `tests/fixtures/legacy-barrier.json` contiene los informes, los
umbrales y los resultados esperados. El conjunto contiene mediciones y
evidencias, con las rutas locales de diagnóstico omitidas.

Para reproducir un informe conservado con su envoltorio `Measured`, usa
`OpenIMG.exe --barrier-report mediciones.json`. El comando compara el resultado
con `referenceDecision` cuando ese campo está presente.

Los prompts auxiliares también se pueden generar sin .NET con `--prompt analysis [version]`, `--prompt comparative [version]`, `--prompt three-way [calibration-id]` y `--prompt corrective <archivo.json>`. El último acepta un contrato correctivo o el JSON de una validación local con `contract` y `report`. Estos comandos imprimen el prompt localmente.

`--library ruta-a-openimg.db` lista proyectos de la base actual en modo de solo lectura. Añadir el ID de un proyecto y, opcionalmente, un desplazamiento devuelve una página de hasta 100 fotos con sus identificadores y estados originales.

## Cola persistente de Restaurar

La cola Rust guarda sus trabajos en `%LOCALAPPDATA%\OpenIMG-Rust\restoration-queue.sqlite3`. Cada intento conserva su conversación, archivo de resultado y SHA-256. Las imágenes descargadas o adjuntadas como resultado se conservan en el almacenamiento interno de OpenIMG.

Para ejecutar las etapas automáticas, agrega la foto y usa el ID que recibas:

```powershell
cargo run --locked --manifest-path rust/Cargo.toml -- --queue add original.jpg
cargo run --locked --manifest-path rust/Cargo.toml -- --queue run 1 models/detection $ort
```

`run` prepara, envía, vincula la conversación, recoge y registra la imagen. SQLite conserva el progreso entre procesos y reinicios. Si el envío previo quedó sin confirmar, abre ChatGPT y comprueba la conversación antes de continuar. Barrier 3 se puede ejecutar por separado mediante `--validate` para diagnóstico.

También puedes ejecutar las etapas individualmente:

```powershell
cargo run --locked --manifest-path rust/Cargo.toml -- --queue prepare 1 models/detection $ort
cargo run --locked --manifest-path rust/Cargo.toml -- --queue compose 1
cargo run --locked --manifest-path rust/Cargo.toml -- --queue link 1 '<URL de la conversación GPT>'
cargo run --locked --manifest-path rust/Cargo.toml -- --queue open 1
cargo run --locked --manifest-path rust/Cargo.toml -- --queue collect 1
cargo run --locked --manifest-path rust/Cargo.toml -- --queue finish-captured 1
cargo run --locked --manifest-path rust/Cargo.toml -- --queue show 1
cargo run --locked --manifest-path rust/Cargo.toml -- --queue export 1 copia-final.png
```

Sustituye `1` por el ID de `add`. Cierra cualquier otra ventana de GPT de OpenIMG Rust antes de `compose`. El comando abre ChatGPT, selecciona el archivo original mediante WebView2 y carga el prompt guardado en un compositor vacío. Revisa el borrador y envíalo en ChatGPT. Cuando la ventana confirma una conversación estable con el mismo prompt, la vincula al trabajo. Si la página no permite verificar el texto, vincula el trabajo explícitamente con `link` una vez que tengas la URL. `open` vuelve al mismo chat.

Si quieres que Rust también pulse **Enviar**, usa `--queue submit <id>` en lugar de `compose`. Este comando envía la foto y el prompt al proveedor cuando encuentra un compositor nuevo, el adjunto esperado y un botón de envío habilitado. Antes del clic registra la reserva en SQLite. Si se interrumpe antes de vincular el chat, consulta `submissionReservedAt` en `--queue show <id>`. Usa `--queue open <id>` para revisar los chats recientes y vincula manualmente solo la conversación que corresponda. Una reserva previa bloquea `submit` y `compose` para ese trabajo.

`collect` abre el chat vinculado y espera una imagen estable. Si aparece una comparación de respuestas, elige la primera. Si hay carrusel, selecciona la primera foto. `capture <id>` permite iniciar en modo manual.

`finish-captured` registra el PNG, JPEG o WebP descargado tras verificar su integridad. `attach-result <id> <archivo>` guarda una copia interna de un resultado local. `export <id> <destino>` copia un resultado recibido a un archivo nuevo y comprueba su SHA-256. `--queue show` muestra el progreso. `--draft-fixture` prueba el adjunto, el prompt y el envío único en WebView2 local.

## Paquete local para Windows x64

Prepara una carpeta con las DLL x64 de los paquetes publicados
`Microsoft.ML.OnnxRuntime` 1.24.4 y `OpenCvSharp4.runtime.win` 4.13.0.20260627.
Los paquetes `.nupkg` se pueden abrir como ZIP. Copia `onnxruntime.dll`,
`OpenCvSharpExtern.dll` y `opencv_videoio_ffmpeg4130_64.dll` desde sus
directorios `runtimes/win-x64/native` a esa carpeta. El empaquetador valida
el SHA-256 de cada DLL y usa las rutas suministradas explícitamente.

Desde el repositorio, crea el paquete en una carpeta nueva:

```powershell
.\rust\package-windows.ps1 -OutputDirectory 'D:\OpenIMG-Rust' -NativeDirectory 'D:\OpenIMG-Native'
```

El paquete contiene `OpenIMG.exe`, el cargador WebView2, las DLL nativas de
OpenCV y ONNX Runtime, y el modelo YOLO con su manifiesto y clases. El modelo
se toma de `models/detection` y se valida contra el SHA-256 del manifiesto.
En el equipo de ejecución se necesita WebView2 Runtime. Abre
`OpenIMG.exe --desktop`. Para una compilación local de prueba, usa
`-Configuration Debug`.

Para actualizar una versión Rust, crea el paquete en una carpeta nueva y
ejecuta el nuevo `OpenIMG.exe`. La cola y los ajustes se leen desde
`%LOCALAPPDATA%\OpenIMG-Rust`. Para consultar una biblioteca anterior de
WPF, usa la importación de historial descrita más abajo. La importación
copia la base y deja los archivos referenciados en sus rutas originales.

Las pruebas locales usan una base de cola temporal para comprobar WebView2 con un compositor sintético, el registro de resultados y la exportación con el mismo SHA-256. Queda pendiente probar este paquete en un Windows limpio y repetir allí el flujo autenticado con un envío autorizado.

## Historial de WPF

```powershell
cargo run --locked --manifest-path rust/Cargo.toml -- --history import "$env:LOCALAPPDATA\OpenIMG\openimg.db"
cargo run --locked --manifest-path rust/Cargo.toml -- --history projects
cargo run --locked --manifest-path rust/Cargo.toml -- --history photos '<id-proyecto>'
cargo run --locked --manifest-path rust/Cargo.toml -- --history jobs '<id-foto>'
cargo run --locked --manifest-path rust/Cargo.toml -- --history attempts '<id-trabajo>'
cargo run --locked --manifest-path rust/Cargo.toml -- --history attempt '<id-intento>'
```

`import` copia la base mediante el respaldo en línea de SQLite, incluido el historial confirmado en WAL. Usa la ruta de la base configurada en WPF si difiere de la del ejemplo. El archivo se guarda en `%LOCALAPPDATA%\OpenIMG-Rust\legacy-history.sqlite3` y el comando se detiene si ya existe. Las consultas conservan los IDs y los valores históricos. La copia guarda rutas a las fotos, candidatos y otros artefactos, que siguen en su ubicación original.

`--history review <id-intento>` compara un resultado histórico cuando están disponibles ambos archivos, sus hashes y el resultado de Barrier 3. `--history open <id-intento>` abre el chat si el punto de recuperación coincide con el intento, el original y el prompt. Usa la sesión Rust y no vuelve a enviar la solicitud. La copia histórica es de consulta. Los intentos antiguos pendientes siguen en la cola de WPF.
