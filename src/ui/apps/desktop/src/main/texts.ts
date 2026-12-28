type TextKey =
  | 'openExternal'
  | 'open'
  | 'cancel'
  | 'insecure'
  | 'crashed'
  | 'sites'
  | 'about'
  | 'quit'
  | 'closeAll'
  | 'closeAllDetail'
  | 'closeAllConfirm'
  | 'saved'
  | 'notSaved';
export type MainTexts = Readonly<Record<TextKey, string>>;

/** The few strings the main process shows itself (dialogs, title); local pages carry their own bundles. */
const texts = {
  en: {
    openExternal: 'Open this link in your web browser?',
    open: 'Open',
    cancel: 'Cancel',
    insecure: 'DEVELOPMENT — no TLS',
    crashed: 'The page stopped unexpectedly and was reloaded.',
    sites: 'Sites…',
    about: 'About Watchpoint',
    quit: 'Quit',
    closeAll: 'Close all Watchpoint windows?',
    closeAllDetail: 'Other windows are open. Closing the main window closes them too; they open again next time.',
    closeAllConfirm: 'Close all',
    saved: 'The file is saved',
    notSaved: 'The file could not be saved completely',
  },
  fr: {
    openExternal: 'Ouvrir ce lien dans votre navigateur ?',
    open: 'Ouvrir',
    cancel: 'Annuler',
    insecure: 'DÉVELOPPEMENT — sans TLS',
    crashed: 'La page s’est arrêtée de façon inattendue et a été rechargée.',
    sites: 'Sites…',
    about: 'À propos de Watchpoint',
    quit: 'Quitter',
    closeAll: 'Fermer toutes les fenêtres Watchpoint ?',
    closeAllDetail:
      'D’autres fenêtres sont ouvertes. Fermer la fenêtre principale les ferme aussi ; elles se rouvriront la prochaine fois.',
    closeAllConfirm: 'Tout fermer',
    saved: 'Le fichier est enregistré',
    notSaved: 'Le fichier n’a pas pu être enregistré entièrement',
  },
  ar: {
    openExternal: 'هل تريد فتح هذا الرابط في متصفح الويب؟',
    open: 'فتح',
    cancel: 'إلغاء',
    insecure: 'تطوير — بدون TLS',
    crashed: 'توقفت الصفحة بشكل غير متوقع وتمت إعادة تحميلها.',
    sites: 'المواقع…',
    about: 'حول Watchpoint',
    quit: 'إنهاء',
    closeAll: 'هل تريد إغلاق كل نوافذ Watchpoint؟',
    closeAllDetail: 'توجد نوافذ أخرى مفتوحة. إغلاق النافذة الرئيسية يغلقها أيضًا، وستُفتح مجددًا في المرة القادمة.',
    closeAllConfirm: 'إغلاق الكل',
    saved: 'تم حفظ الملف',
    notSaved: 'تعذّر حفظ الملف كاملًا',
  },
} satisfies Record<string, Record<TextKey, string>>;

/** Texts for the OS locale (`app.getLocale()`), English when not supported. */
export function mainTexts(locale: string): MainTexts {
  const language = locale.toLowerCase().split(/[-_]/)[0];
  return language === 'fr' ? texts.fr : language === 'ar' ? texts.ar : texts.en;
}
