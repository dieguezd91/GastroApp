import { formatARS } from './format.mjs';

/**
 * Per-rubro SEO, copy, visual preview, and FAQ data.
 * Only /rubros/cafeterias/ uses the cafeteria product screenshot;
 * the remaining 5 rubros render honest rubro-specific preview placeholders
 * with zero cafeteria products or cafeteria screenshots.
 */
export const RUBROS = [
  {
    slug: 'cafeterias',
    shortName: 'Cafeterías',
    cardTitle: 'Sistema para cafeterías',
    cardSummary: 'Costo exacto por bebida (gramos de café, ml de leche y descartables), caja ágil en hora pico y alertas de stock.',
    cardCta: 'Ver para cafeterías',
    title: 'Sistema para cafeterías en Argentina — Recetas, costos y caja | Mandil',
    description:
      'Calculá el costo real de cada café, leche y pastelería con 30 días gratis en Recetas y Costos. Escalá a POS offline, arqueo y facturación ARCA incluida en Local en Marcha.',
    h1: 'Sistema para cafeterías en Argentina',
    kicker: 'Mandil para cafeterías y coffee shops',
    lead: 'Controlá el costo real de cada espresso, latte y porción de pastelería cuando sube el café en grano o la leche. Arrancá 30 días gratis en Recetas y Costos y sumá mostrador y ARCA cuando lo necesites.',
    recommendedPlan: 'Recetas y Costos (30 días gratis) — Cafetería',
    heroMedia: {
      type: 'image',
      cropBase: '/assets/crop-receta',
      widths: [480, 960],
      width: 960,
      height: 840,
      fullBase: '/assets/screen-recetas',
      fullTitle: 'Recetas y costos — Mandil',
      alt: 'Recorte legible de la receta Café con leche en Mandil mostrando ingredientes, costo por porción y precio de venta',
      frameLabel: 'Mandil · Receta Café con leche',
      metricLabel: 'Receta: Café con leche',
      metricValue: `${formatARS(1033)} costo · ${formatARS(4200)} venta`,
      metricBadge: 'Margen 75,4 %',
    },
    benefits: [
      {
        title: 'Costo exacto por taza y descartables',
        body: 'Cargás el café por kilo, la leche por litro y los vasos por bulto: Mandil convierte automáticamente a gramos, mililitros y unidades para darte el costo real por bebida.',
      },
      {
        title: 'Mostrador veloz en hora pico',
        body: 'En Local en Marcha cobrás con efectivo, transferencia y tarjeta combinados, sumás observaciones ("leche descremada", "sin azúcar") y descontás insumos sin frenar la fila.',
      },
      {
        title: 'Arqueo de turno y ARCA incluida',
        body: 'Cerrás cada turno contando billetes argentinos en dos minutos y emitís factura electrónica ARCA (Monotributo o Responsable Inscripto) directo desde caja.',
      },
    ],
    faqs: [
      {
        q: '¿Puedo incluir vasos descartables, tapas y servilletas dentro de la receta del café?',
        a: 'Sí. Cargás el bulto de vasos o tapas como insumo por unidad y lo sumás a las recetas de take away para que el costo refleje el envase real.',
      },
      {
        q: '¿Cómo maneja la merma de leche o café al calibrar el molino?',
        a: 'Cada receta y subreceta admite rendimientos y mermas, de modo que el costo por taza contempla el consumo real de barra y no solo la teoría.',
      },
      {
        q: '¿Sirve para una cafetería chica con un solo mostrador y sin tablets?',
        a: 'Sí. Corre en el navegador de la compu o tablet que ya tenés en la barra y no exige comprar equipamiento propietario.',
      },
    ],
  },
  {
    slug: 'rotiserias',
    shortName: 'Rotiserías',
    cardTitle: 'Sistema para rotiserías',
    cardSummary: 'Porciones y peso controlado, actualización rápida de precios cuando sube la carne o verduras, y despacho por mostrador o retiro.',
    cardCta: 'Ver para rotiserías',
    title: 'Sistema para rotiserías en Argentina — Costos por porción y caja | Mandil',
    description:
      'Controlá el costo real de cada milanesa, empanada y guarnición ante subas de carne y verduras. 30 días gratis en Recetas y Costos, y POS offline con ARCA desde Local en Marcha.',
    h1: 'Sistema para rotiserías en Argentina',
    kicker: 'Mandil para rotiserías y casas de comidas',
    lead: 'Cuando sube la carne, el aceite o las bandejas descartables, sabés en el momento qué porciones y guarniciones perdieron margen. Probá Recetas y Costos 30 días gratis sin tarjeta.',
    recommendedPlan: 'Recetas y Costos (30 días gratis) — Rotisería',
    heroMedia: {
      type: 'placeholder',
      frameLabel: 'Mandil · Costeo y porciones para rotisería',
      badge: 'Vista de rotisería',
      exampleTitle: 'Milanesa Napolitana con fritas',
      exampleSubtitle: 'Receta estandarizada · 1 porción con guarnición',
      items: [
        { label: 'Bola de lomo + rebozado', detail: '220 gr carne · conversión kg → gr' },
        { label: 'Salsa fileto (subreceta) + muzzarella', detail: 'Actualiza costo al cargar factura' },
        { label: 'Papas fritas + bandeja aluminio', detail: 'Merma de fritura y packaging incluidos' },
      ],
      pendingNote: 'Captura real de demo de rotisería en preparación. Podés explorar el flujo completo en la demo.',
    },
    benefits: [
      {
        title: 'Subrecetas de rellenos, salsas y guarniciones',
        body: 'Cargás una vez la receta del relleno de empanadas o la salsa fileto: al subir la carne o el tomate en la factura del proveedor, se recalculan todos los platos que la usan.',
      },
      {
        title: 'Control de porciones en el pico del mediodía',
        body: 'En Local en Marcha ves cuántas porciones quedan disponibles al tomar pedidos de mostrador o retiro para evitar prometer platos agotados.',
      },
      {
        title: 'Caja diaria, retiros a proveedores y ARCA',
        body: 'Registrás pagos chicos en efectivo a proveedores de verdulería o flete con motivo auditado, cerrás el arqueo por billetes y facturás vía ARCA desde el mismo lugar.',
      },
    ],
    faqs: [
      {
        q: '¿Puedo armar subrecetas como relleno de empanadas, salsa o puré y usarlas en varios platos?',
        a: 'Sí. Creás la subreceta con su rendimiento total (por ejemplo, 5 kg de relleno) y la vinculás a cada plato o docena; si cambia un ingrediente se actualizan todos.',
      },
      {
        q: '¿Cómo actualizo costos cuando la verdulería o carnicería cambia precios cada semana?',
        a: 'Cargás la nueva factura o remito de compra con el precio actualizado del insumo y Mandil recalcula al instante los platos afectados y alerta si cayó el margen.',
      },
      {
        q: '¿Puedo imprimir comandas de cocina y tickets de mostrador?',
        a: 'Sí. Desde Local en Marcha funciona con impresoras térmicas estándar de 58 mm u 80 mm (USB, LAN o Bluetooth) y facturación electrónica ARCA incluida.',
      },
    ],
  },
  {
    slug: 'panaderias',
    shortName: 'Panaderías',
    cardTitle: 'Sistema para panaderías',
    cardSummary: 'Recetas por tanda y producción por lotes que descuentan materia prima una sola vez, sin doble descuento al vender.',
    cardCta: 'Ver para panaderías',
    title: 'Sistema para panaderías y pastelerías en Argentina — Lotes y costos | Mandil',
    description:
      'Calculá el costo real por tanda de facturas, panes y tortas con 30 días gratis en Recetas y Costos. Sumá caja, ARCA y producción por lotes sin doble descuento.',
    h1: 'Sistema para panaderías y pastelerías',
    kicker: 'Mandil para panaderías, confiterías y pastelería',
    lead: 'Estandarizá tus recetas por tanda (harina, manteca, dulce de leche y mermas) para saber cuánto te deja cada docena, kilo de pan o torta entera antes de fijar el precio.',
    recommendedPlan: 'Recetas y Costos (30 días gratis) — Panadería',
    heroMedia: {
      type: 'placeholder',
      frameLabel: 'Mandil · Costos por tanda y lotes',
      badge: 'Vista de panadería',
      exampleTitle: 'Facturas surtidas (tanda x 48 u.)',
      exampleSubtitle: 'Rendimiento por horneada → costo exacto por unidad y docena',
      items: [
        { label: 'Harina 0000 + manteca + levadura', detail: 'Compra por bolsa 25 kg → costo por gr' },
        { label: 'Dulce de leche + pastelera (subreceta)', detail: 'Merma de horneado contemplada' },
        { label: 'Lote elaborado sin doble descuento', detail: 'Baja materia prima al hornear, producto al vender' },
      ],
      pendingNote: 'Captura real de demo de panadería en preparación. Podés explorar el flujo en la demo.',
    },
    benefits: [
      {
        title: 'Rendimiento por tanda y costo por docena o porción',
        body: 'Cargás la receta de una horneada completa (por ejemplo 48 facturas o una torta de 12 porciones) y Mandil divide el costo exacto por unidad, docena o porción.',
      },
      {
        title: 'Producción por lotes sin doble descuento',
        body: 'En Salón y Producción registrás cada tanda elaborada: baja harina y manteca de depósito y sube el stock terminado listo para mostrador.',
      },
      {
        title: 'Compras a molinos y distribuidores con IVA A, B o C',
        body: 'Registrás facturas discriminando alícuotas de IVA (10,5 % y 21 %) y otros impuestos para mantener el costo real de tu materia prima siempre al día.',
      },
    ],
    faqs: [
      {
        q: '¿Si elaboro una tanda a la mañana, el sistema descuenta la harina dos veces cuando vendo?',
        a: 'No. Con producción por lotes (plan Salón y Producción), la materia prima se descuenta al registrar la horneada y al vender en mostrador solo descuenta el producto terminado.',
      },
      {
        q: '¿Puedo calcular el costo de tortas por encargo con varias bases y rellenos?',
        a: 'Sí. Armás bizcochuelo, ganache y rellenos como subrecetas y los combinás en cada torta junto con la caja y base de cartón.',
      },
      {
        q: '¿Maneja compras de harina con IVA al 10,5 % y otros insumos al 21 %?',
        a: 'Sí. La carga de facturas de compra discrimina comprobantes A, B o C y distintas alícuotas de IVA para reflejar el costo neto o final según tu condición fiscal.',
      },
    ],
  },
  {
    slug: 'hamburgueserias',
    shortName: 'Hamburgueserías',
    cardTitle: 'Sistema para hamburgueserías',
    cardSummary: 'Control de medallones, pan, combos y extras, descuento automático al cobrar y cálculo limpio de margen frente a apps.',
    cardCta: 'Ver para hamburgueserías',
    title: 'Sistema para hamburgueserías en Argentina — Combos, stock y margen | Mandil',
    description:
      'Medí la ganancia real de cada burger, combo y papas con 30 días gratis en Recetas y Costos. Sumá POS offline, control de stock y ARCA desde Local en Marcha.',
    h1: 'Sistema para hamburgueserías en Argentina',
    kicker: 'Mandil para hamburgueserías y smash burgers',
    lead: 'Entre medallones, pan de papa, cheddar, papas y packaging, un aumento del 15 % puede comerte la ganancia en una semana. Controlá el costo real de cada combo desde el día uno.',
    recommendedPlan: 'Recetas y Costos (30 días gratis) — Hamburguesería',
    heroMedia: {
      type: 'placeholder',
      frameLabel: 'Mandil · Escandallo y combos para hamburguesería',
      badge: 'Vista de hamburguesería',
      exampleTitle: 'Burger Doble Cheddar + Papas',
      exampleSubtitle: 'Escandallo por combo con packaging de delivery incluido',
      items: [
        { label: '2 medallones 110 gr + pan de papa', detail: 'Descuento exacto de carne y panes' },
        { label: 'Cheddar + salsa casa (subreceta) + papas', detail: 'Alerta automática si sube un insumo' },
        { label: 'Caja burger + papel manteca + bolsa', detail: 'Margen real mostrador vs. apps de delivery' },
      ],
      pendingNote: 'Captura real de demo de hamburguesería en preparación. Podés explorar el flujo en la demo.',
    },
    benefits: [
      {
        title: 'Escandallo exacto de burgers, combos y extras',
        body: 'Calculás el costo real sumando medallones, queso, pan, aderezos, papas y caja de envío para definir precios rentables en mostrador y en apps.',
      },
      {
        title: 'Control de medallones y panes en vivo',
        body: 'Desde Local en Marcha cada venta descuenta automáticamente los insumos de la receta y avisa en caja cuando quedan pocas unidades disponibles.',
      },
      {
        title: 'Turno nocturno offline y factura ARCA incluida',
        body: 'Si se cae internet un viernes a la noche, el POS sigue cobrando y sincroniza al volver la señal; la facturación ARCA está incluida desde Local en Marcha.',
      },
    ],
    faqs: [
      {
        q: '¿Puedo calcular el margen real de un combo vendido por apps con comisión del 25 % al 30 %?',
        a: 'Sí. Al tener el costo exacto del combo y su packaging, podés definir precios diferenciados por canal para no perder plata con las comisiones.',
      },
      {
        q: '¿Cómo controlo si faltan panes o medallones al cierre de la noche?',
        a: 'Cada venta descuenta stock según la receta y podés contrastarlo contra el conteo físico en el libro de movimientos para detectar mermas o desvíos.',
      },
      {
        q: '¿Qué pasa si se corta internet en pleno despacho de sábado a la noche?',
        a: 'En Local en Marcha el punto de venta sigue registrando ventas localmente y sincroniza sin duplicados apenas vuelve la conexión.',
      },
    ],
  },
  {
    slug: 'bares',
    shortName: 'Bares de barrio',
    cardTitle: 'Sistema para bares de barrio',
    cardSummary: 'Mesas y rondas desde el celular de cada mozo con PIN, división de cuenta y control de stock de barra y cocina.',
    cardCta: 'Ver para bares',
    title: 'Sistema para bares de barrio en Argentina — Mesas, mozos y caja | Mandil',
    description:
      'Controlá costos de cocina y barra con 30 días gratis en Recetas y Costos. Escalá a POS + ARCA en Local en Marcha y mesas con celular para mozos en Salón y Producción.',
    h1: 'Sistema para bares de barrio y cervecerías',
    kicker: 'Mandil para bares, cervecerías y restó',
    lead: 'Ordená el costo real de tus pintas, tragos y tapeo con 30 días gratis en Recetas y Costos. Cuando sumás salón, cada mozo toma rondas desde su celular y cerrás la caja nocturna sin diferencias.',
    recommendedPlan: 'Recetas y Costos (30 días gratis) — Bar',
    heroMedia: {
      type: 'placeholder',
      frameLabel: 'Mandil · Costos de barra y cierre nocturno',
      badge: 'Vista de bar y cervecería',
      exampleTitle: 'Pinta IPA 500 ml + Tabla de tapeo',
      exampleSubtitle: 'Conversión barril → pinta + control de cocina y arqueo',
      items: [
        { label: 'Barril 50 L → porción 500 ml + merma', detail: 'Costo real por pinta servida' },
        { label: 'Tragos y tapeo estandarizados', detail: 'Recetas por ml y gr actualizadas por compra' },
        { label: 'Mozos con PIN + arqueo nocturno', detail: 'Rondas a cocina/barra sin comprar tablets' },
      ],
      pendingNote: 'Captura real de demo de bar en preparación. Podés explorar el flujo en la demo.',
    },
    benefits: [
      {
        title: 'Mozos con su propio celular (sin comprar tablets)',
        body: 'En Salón y Producción cada mozo entra con su PIN desde su teléfono para abrir mesas y enviar rondas a cocina o barra, sin ver tu caja ni tus costos.',
      },
      {
        title: 'Cierres nocturnos auditados por turno',
        body: 'El arqueo por denominación de billetes compara el efectivo físico contra el saldo esperado en vivo y registra retiros o propinas sin planillas aparte.',
      },
      {
        title: 'Factura ARCA incluida desde Local en Marcha',
        body: 'Emitís comprobantes electrónicos para Monotributo o Responsable Inscripto sin hardware fiscal cerrado ni módulos pagos aparte.',
      },
    ],
    faqs: [
      {
        q: '¿Los mozos pueden ver la facturación total o los costos del bar desde su celular?',
        a: 'No. Cada rol tiene permisos acotados: los mozos entran con PIN solo a operar mesas y pedidos, sin acceso a caja, reportes ni costos de recetas.',
      },
      {
        q: '¿Cómo cargo un barril de cerveza de 50 litros para saber el costo por pinta?',
        a: 'Cargás el barril en litros y armás la receta de la pinta en 500 ml contemplando el porcentaje de merma de pinchado y espuma.',
      },
      {
        q: '¿Permite dividir la cuenta de una mesa entre varios medios de pago?',
        a: 'Sí. Podés cobrar pagos combinados (efectivo, transferencia y tarjetas) en la misma venta y emitir comprobante ARCA desde Local en Marcha.',
      },
    ],
  },
  {
    slug: 'viandas-delivery',
    shortName: 'Viandas y delivery',
    cardTitle: 'Sistema para viandas y delivery',
    cardSummary: 'Escandallos por menú semanal, pedidos por WhatsApp, clientes frecuentes y rendición clara de envíos propios.',
    cardCta: 'Ver para viandas y delivery',
    title: 'Sistema para viandas y delivery propio en Argentina | Mandil',
    description:
      'Calculá el costo real de cada vianda y menú semanal con 30 días gratis en Recetas y Costos. Sumá pedidos, caja offline y facturación ARCA desde Local en Marcha.',
    h1: 'Sistema para viandas y delivery propio',
    kicker: 'Mandil para casas de viandas, dark kitchens y envío propio',
    lead: 'Calculá el margen real de cada vianda incluyendo bandejas, tapas y etiquetas antes de publicar el menú semanal. Probá Recetas y Costos 30 días gratis sin tarjeta.',
    recommendedPlan: 'Recetas y Costos (30 días gratis) — Viandas y delivery',
    heroMedia: {
      type: 'placeholder',
      frameLabel: 'Mandil · Escandallo de viandas y menú semanal',
      badge: 'Vista de viandas',
      exampleTitle: 'Pack semanal 5 viandas (con envases)',
      exampleSubtitle: 'Costeo por porción + bandejas microondas y etiquetas',
      items: [
        { label: '5 platos rotativos por porción', detail: 'Rendimiento exacto en gramos y unidades' },
        { label: 'Bandejas aptas freezer + etiquetas', detail: 'Packaging integrado al costo unitario' },
        { label: 'Recálculo al instante por compra', detail: 'Sabés cuánto cobrar antes de publicar la semana' },
      ],
      pendingNote: 'Captura real de demo de viandas en preparación. Podés explorar el flujo en la demo.',
    },
    benefits: [
      {
        title: 'Escandallos claros para menús que rotan cada semana',
        body: 'Armás tus platos una vez y, cada semana que comprás insumos, ves en segundos si el precio del pack semanal mantiene el margen que necesitás.',
      },
      {
        title: 'Delivery propio y rendición ordenada',
        body: 'En Local en Marcha registrás clientes frecuentes, distinguís efectivo vs. transferencia y controlás qué está pago y qué queda por cobrar.',
      },
      {
        title: 'Producción por lotes y facturación ARCA',
        body: 'Emitís factura ARCA desde Local en Marcha y, si cocinás tandas grandes por anticipado, sumás producción por lotes en Salón y Producción.',
      },
    ],
    faqs: [
      {
        q: '¿Sirve si cocino desde mi casa o cocina cerrada sin salón ni mostrador?',
        a: 'Sí. Podés usar solo el plan Recetas y Costos para costear tus packs semanales y controlar compras, y sumar Local en Marcha si querés registrar pedidos y emitir factura ARCA.',
      },
      {
        q: '¿Puedo calcular el costo total de un pack de 5 o 10 viandas distintas?',
        a: 'Sí. Cada vianda tiene su receta y costo por porción, incluyendo bandeja y tapa, para armar combos semanales sabiendo exactamente cuánto te queda limpio.',
      },
      {
        q: '¿Puedo importar mi lista actual de ingredientes desde Excel?',
        a: 'Sí. Durante la activación asistida te ayudamos a cargar tus insumos y recetas base desde planillas Excel o CSV.',
      },
    ],
  },
];
