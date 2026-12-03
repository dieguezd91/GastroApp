/**
 * Single source of truth for Mandil commercial website configuration.
 *
 * Legal fields default to empty strings intentionally — never invent legal data.
 * Any footer, legal, or contact block that depends on an empty field is omitted
 * from generated HTML by the build script.
 */

export const SITE_CONFIG = {
  brand: {
    name: 'Mandil',
    slogan: 'Tu receta clara. Tu negocio en orden.',
    country: 'Argentina',
    year: 2026,
    lastUpdatedLegal: 'noviembre de 2026',
  },

  urls: {
    site: 'https://mandilapp.com',
    demo: 'https://demo.mandilapp.com',
    web3formsEndpoint: 'https://api.web3forms.com/submit',
    web3formsKey: 'f138c312-c8cb-4c85-aeb6-8d28726b69b8',
  },

  contact: {
    email: 'contacto@mandilapp.com',
    supportHours: 'lunes a viernes de 9 a 18 hs (ART)',
    activationSla: 'menos de 24 hs hábiles',
  },

  // Completar aquí los datos reales antes de facturar.
  // Todo bloque que dependa de un campo vacío no se renderiza en el HTML generado.
  legal: {
    razonSocial: '',
    cuit: '',
    domicilio: '',
    jurisdiccion: '',
    whatsapp: '',        // Solo dígitos internacionales sin espacios, ej.: '5491155551234'
    whatsappDisplay: '', // Texto visible, ej.: '+54 9 11 5555-1234'
  },

  // How Mandil itself invoices its subscriptions. Monotributo issues Factura C:
  // published prices are final and never show "+ IVA" (the build enforces it).
  billing: {
    taxRegime: 'Monotributo',
    invoiceType: 'Factura C',
  },

  cta: {
    trialLabel: 'Pedir 30 días gratis',
    modalSubmitLabel: 'Pedir activación',
    demoLabel: 'Ver demo',
  },

  plans: {
    recetas: {
      id: 'recetas',
      name: 'Recetas y Costos',
      trialTag: '30 días gratis · 1.ª vez',
      description: 'Ordená tus costos y márgenes antes de cambiar de caja.',
      monthly: 6900,
      annualMonthly: 5500,
      annualTotal: 66000,
      annualSavings: 16800,
      trialNote: '30 días gratis sin tarjeta',
      planValue: 'Recetas y Costos (30 días gratis)',
    },
    local: {
      id: 'local',
      name: 'Local en Marcha',
      badge: 'ARCA incluida',
      description: 'Mostrador, stock automático, arqueo de caja y factura electrónica.',
      monthly: 19900,
      annualMonthly: 15900,
      annualTotal: 190800,
      annualSavings: 48000,
      trialNote: 'Pasás desde Recetas sin perder tus datos',
      planValue: 'Local en Marcha',
    },
    salon: {
      id: 'salon',
      name: 'Salón y Producción',
      badge: 'Local completo',
      description: 'Mesas con celular, comandas de cocina y elaboración por lotes.',
      monthly: 34900,
      annualMonthly: 27900,
      annualTotal: 334800,
      annualSavings: 84000,
      trialNote: 'Para locales con salón o elaboración propia',
      planValue: 'Salón y Producción',
    },
  },
};
