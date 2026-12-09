/** Texts of the shell's pages, embedded (spec DSK §13: no network on local pages). */
const en = {
  appName: 'Watchpoint',
  sitesTitle: 'Sites',
  sitesIntro: 'Choose the Watchpoint site to connect to, or add one with the address of one of its nodes.',
  noSites: 'No site yet.',
  addSite: 'Add a site',
  siteUrl: 'Node address',
  siteUrlHint: 'For example https://wp1.plant.local:8443',
  add: 'Add',
  adding: 'Connecting…',
  connect: 'Connect',
  remove: 'Remove',
  removeConfirm: 'Remove the site {name}? Its saved sign-in is deleted too.',
  active: 'Current',
  managed: 'Managed by your administrator',
  trustPinned: 'Site certificate authority {fingerprint}',
  trustSystem: 'Certificates trusted by this computer',
  errorInvalidUrl: 'Enter an https:// address without user name or password.',
  errorUnreachable: 'The address does not answer. Check it and the network.',
  errorNotANode: 'This address is not a Watchpoint node.',
  errorInvalidCa: 'The node sent an invalid site certificate authority.',
  errorCaMismatch: 'The node’s certificate was not issued by the certificate authority it offers. Do not continue.',
  trustTitle: 'Trust this site?',
  trustIntro:
    'The node {url} uses its own site certificate authority. Compare this fingerprint with the one shown by the setup wizard or by “wpctl status” on the node, through another channel than this connection.',
  fingerprint: 'SHA-256 fingerprint',
  profileName: 'Name of the site on this computer',
  trustAccept: 'The fingerprints match: trust',
  trustReject: 'Cancel',
  trustExpired: 'This request expired. Add the site again.',
  noPending: 'Nothing to confirm.',
  backToSites: 'Back to sites',
  changedTitle: 'The site’s certificate has changed',
  changedIntro:
    'The nodes of {name} now present a certificate that was not issued by the certificate authority trusted for this site. The connection was blocked.',
  changedExpected: 'Trusted fingerprint',
  changedPresented: 'Presented fingerprint',
  changedNone: 'none',
  changedAdvice:
    'If your administrator renewed the site certificate authority, remove the site and add it again after comparing the new fingerprint. Otherwise, report it: someone may be intercepting the connection.',
  offlineTitle: 'No node answers',
  offlineIntro: 'None of the nodes of {name} could be reached.',
  offlineNext: 'Next attempt in {seconds} s',
  offlineTrying: 'Trying…',
  retryNow: 'Retry now',
  switchSite: 'Switch site',
  aboutTitle: 'About Watchpoint',
  shellVersion: 'Version',
  instanceId: 'Installation identifier',
  tokensPersistent: 'Sign-ins are kept, encrypted by the operating system.',
  tokensMemory: 'This computer offers no secure storage: you sign in at each start.',
  back: 'Back',
} as const;

type Key = keyof typeof en;
export type Texts = Record<Key, string>;

const fr: Texts = {
  appName: 'Watchpoint',
  sitesTitle: 'Sites',
  sitesIntro: 'Choisissez le site Watchpoint auquel vous connecter, ou ajoutez-en un avec l’adresse d’un de ses nœuds.',
  noSites: 'Aucun site pour l’instant.',
  addSite: 'Ajouter un site',
  siteUrl: 'Adresse du nœud',
  siteUrlHint: 'Par exemple https://wp1.usine.local:8443',
  add: 'Ajouter',
  adding: 'Connexion…',
  connect: 'Se connecter',
  remove: 'Supprimer',
  removeConfirm: 'Supprimer le site {name} ? Sa connexion enregistrée est supprimée aussi.',
  active: 'Actuel',
  managed: 'Géré par votre administrateur',
  trustPinned: 'Autorité de certification du site {fingerprint}',
  trustSystem: 'Certificats approuvés par cet ordinateur',
  errorInvalidUrl: 'Saisissez une adresse https:// sans nom d’utilisateur ni mot de passe.',
  errorUnreachable: 'L’adresse ne répond pas. Vérifiez-la ainsi que le réseau.',
  errorNotANode: 'Cette adresse n’est pas un nœud Watchpoint.',
  errorInvalidCa: 'Le nœud a envoyé une autorité de certification de site invalide.',
  errorCaMismatch:
    'Le certificat du nœud n’a pas été émis par l’autorité de certification qu’il propose. Ne continuez pas.',
  trustTitle: 'Faire confiance à ce site ?',
  trustIntro:
    'Le nœud {url} utilise sa propre autorité de certification. Comparez cette empreinte avec celle affichée par l’assistant d’installation ou par « wpctl status » sur le nœud, par un autre canal que cette connexion.',
  fingerprint: 'Empreinte SHA-256',
  profileName: 'Nom du site sur cet ordinateur',
  trustAccept: 'Les empreintes correspondent : faire confiance',
  trustReject: 'Annuler',
  trustExpired: 'Cette demande a expiré. Ajoutez le site à nouveau.',
  noPending: 'Rien à confirmer.',
  backToSites: 'Retour aux sites',
  changedTitle: 'Le certificat du site a changé',
  changedIntro:
    'Les nœuds de {name} présentent maintenant un certificat qui n’a pas été émis par l’autorité de certification approuvée pour ce site. La connexion a été bloquée.',
  changedExpected: 'Empreinte approuvée',
  changedPresented: 'Empreinte présentée',
  changedNone: 'aucune',
  changedAdvice:
    'Si votre administrateur a renouvelé l’autorité de certification du site, supprimez le site puis ajoutez-le à nouveau après avoir comparé la nouvelle empreinte. Sinon, signalez-le : quelqu’un intercepte peut-être la connexion.',
  offlineTitle: 'Aucun nœud ne répond',
  offlineIntro: 'Aucun des nœuds de {name} n’a pu être joint.',
  offlineNext: 'Prochaine tentative dans {seconds} s',
  offlineTrying: 'Tentative…',
  retryNow: 'Réessayer',
  switchSite: 'Changer de site',
  aboutTitle: 'À propos de Watchpoint',
  shellVersion: 'Version',
  instanceId: 'Identifiant d’installation',
  tokensPersistent: 'Les connexions sont conservées, chiffrées par le système d’exploitation.',
  tokensMemory: 'Cet ordinateur n’offre pas de stockage sécurisé : vous vous connectez à chaque démarrage.',
  back: 'Retour',
};

const ar: Texts = {
  appName: 'Watchpoint',
  sitesTitle: 'المواقع',
  sitesIntro: 'اختر موقع Watchpoint الذي تريد الاتصال به، أو أضف موقعًا بعنوان إحدى عُقده.',
  noSites: 'لا يوجد موقع بعد.',
  addSite: 'إضافة موقع',
  siteUrl: 'عنوان العقدة',
  siteUrlHint: 'مثال: https://wp1.plant.local:8443',
  add: 'إضافة',
  adding: 'جارٍ الاتصال…',
  connect: 'اتصال',
  remove: 'حذف',
  removeConfirm: 'حذف الموقع {name}؟ سيُحذف تسجيل الدخول المحفوظ أيضًا.',
  active: 'الحالي',
  managed: 'يديره المسؤول',
  trustPinned: 'سلطة شهادات الموقع {fingerprint}',
  trustSystem: 'الشهادات الموثوقة لدى هذا الحاسوب',
  errorInvalidUrl: 'أدخل عنوان https:// بدون اسم مستخدم أو كلمة مرور.',
  errorUnreachable: 'العنوان لا يستجيب. تحقق منه ومن الشبكة.',
  errorNotANode: 'هذا العنوان ليس عقدة Watchpoint.',
  errorInvalidCa: 'أرسلت العقدة سلطة شهادات موقع غير صالحة.',
  errorCaMismatch: 'شهادة العقدة لم تصدر عن سلطة الشهادات التي تعرضها. لا تتابع.',
  trustTitle: 'هل تثق بهذا الموقع؟',
  trustIntro:
    'تستخدم العقدة {url} سلطة شهادات خاصة بالموقع. قارن هذه البصمة بتلك التي يعرضها معالج الإعداد أو الأمر «wpctl status» على العقدة، عبر قناة غير هذا الاتصال.',
  fingerprint: 'بصمة SHA-256',
  profileName: 'اسم الموقع على هذا الحاسوب',
  trustAccept: 'البصمتان متطابقتان: ثقة',
  trustReject: 'إلغاء',
  trustExpired: 'انتهت صلاحية هذا الطلب. أضف الموقع مرة أخرى.',
  noPending: 'لا شيء للتأكيد.',
  backToSites: 'العودة إلى المواقع',
  changedTitle: 'تغيّرت شهادة الموقع',
  changedIntro: 'تقدّم عُقد {name} الآن شهادة لم تصدر عن سلطة الشهادات الموثوقة لهذا الموقع. تم حظر الاتصال.',
  changedExpected: 'البصمة الموثوقة',
  changedPresented: 'البصمة المقدَّمة',
  changedNone: 'لا شيء',
  changedAdvice:
    'إذا جدّد المسؤول سلطة شهادات الموقع، احذف الموقع ثم أضفه مجددًا بعد مقارنة البصمة الجديدة. وإلا فأبلغ عن ذلك: قد يكون هناك من يعترض الاتصال.',
  offlineTitle: 'لا توجد عقدة تستجيب',
  offlineIntro: 'تعذّر الوصول إلى أي من عُقد {name}.',
  offlineNext: 'المحاولة التالية خلال {seconds} ث',
  offlineTrying: 'جارٍ المحاولة…',
  retryNow: 'إعادة المحاولة الآن',
  switchSite: 'تغيير الموقع',
  aboutTitle: 'حول Watchpoint',
  shellVersion: 'الإصدار',
  instanceId: 'معرّف التثبيت',
  tokensPersistent: 'تُحفظ عمليات تسجيل الدخول مشفّرة بواسطة نظام التشغيل.',
  tokensMemory: 'لا يوفّر هذا الحاسوب تخزينًا آمنًا: ستسجّل الدخول عند كل تشغيل.',
  back: 'رجوع',
};

export type Translate = (key: Key, values?: Record<string, string | number>) => string;

/** Texts for a browser language (`navigator.language`): en, fr or ar. */
export function textsFor(language: string): { lang: 'en' | 'fr' | 'ar'; dir: 'ltr' | 'rtl'; t: Translate } {
  const lang = language.toLowerCase().startsWith('fr') ? 'fr' : language.toLowerCase().startsWith('ar') ? 'ar' : 'en';
  const bundle: Texts = lang === 'fr' ? fr : lang === 'ar' ? ar : en;
  const t: Translate = (key, values = {}) =>
    bundle[key].replace(/\{(\w+)\}/g, (match, name: string) => {
      const value = values[name];
      // Isolates inserted values (URLs, fingerprints) so they render correctly in right-to-left text.
      return value === undefined ? match : `⁨${String(value)}⁩`;
    });
  return { lang, dir: lang === 'ar' ? 'rtl' : 'ltr', t };
}

export const bundles = { en, fr, ar };
