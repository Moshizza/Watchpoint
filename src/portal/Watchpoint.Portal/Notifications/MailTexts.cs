namespace Watchpoint.Portal.Notifications;

internal enum MailKind
{
    Invitation,
    PasswordForgotten,
    SecondFactorReset,
    LicenceIssued,
    LicenceRenewed,
    RenewalDue,
}

/// <summary>The texts of the portal's e-mails in the languages of the portal; <c>{0}</c> is the link, <c>{1}</c> the list of sites.</summary>
internal static class MailTexts
{
    public static IReadOnlyList<string> Languages { get; } = ["en", "fr", "ar"];

    public static (string Subject, string Body) For(MailKind kind, string language) => (kind, language) switch
    {
        (MailKind.Invitation, "fr") => (
            "Votre compte du portail de licences Watchpoint",
            "Bonjour,\n\nUn compte a été créé pour vous sur le portail de licences Watchpoint. Choisissez votre mot de passe avec ce lien, valable 24 heures :\n\n{0}\n\nSi vous n'attendiez pas ce message, ignorez-le."),
        (MailKind.Invitation, "ar") => (
            "حسابك في بوابة تراخيص Watchpoint",
            "مرحبًا،\n\nتم إنشاء حساب لك في بوابة تراخيص Watchpoint. اختر كلمة المرور من خلال هذا الرابط الصالح لمدة 24 ساعة:\n\n{0}\n\nإذا لم تكن تتوقع هذه الرسالة فتجاهلها."),
        (MailKind.Invitation, _) => (
            "Your account on the Watchpoint licensing portal",
            "Hello,\n\nAn account was created for you on the Watchpoint licensing portal. Choose your password with this link, valid for 24 hours:\n\n{0}\n\nIf you did not expect this message, ignore it."),
        (MailKind.SecondFactorReset, "fr") => (
            "Nouvel accès au portail de licences Watchpoint",
            "Bonjour,\n\nUn administrateur a réinitialisé votre second facteur. Votre ancien mot de passe n'est plus valable. Choisissez-en un nouveau avec ce lien, valable 24 heures, puis configurez votre second facteur :\n\n{0}\n\nSi vous ne l'avez pas demandé, prévenez votre administrateur."),
        (MailKind.SecondFactorReset, "ar") => (
            "وصول جديد إلى بوابة تراخيص Watchpoint",
            "مرحبًا،\n\nأعاد أحد المسؤولين تعيين عامل التحقق الثاني الخاص بك، ولم تعد كلمة المرور القديمة صالحة. اختر كلمة مرور جديدة من خلال هذا الرابط الصالح لمدة 24 ساعة، ثم قم بإعداد عامل التحقق الثاني:\n\n{0}\n\nإذا لم تطلب ذلك فأبلغ المسؤول لديك."),
        (MailKind.SecondFactorReset, _) => (
            "New access to the Watchpoint licensing portal",
            "Hello,\n\nAn administrator reset your second factor. Your old password is no longer valid. Choose a new one with this link, valid for 24 hours, then set up your second factor:\n\n{0}\n\nIf you did not ask for it, tell your administrator."),
        (MailKind.LicenceIssued, "fr") => (
            "Votre licence Watchpoint est prête",
            "Bonjour,\n\nLa licence que vous avez demandée est prête. Téléchargez-la dans le portail :\n\n{0}"),
        (MailKind.LicenceIssued, "ar") => (
            "ترخيص Watchpoint الخاص بك جاهز",
            "مرحبًا،\n\nالترخيص الذي طلبته جاهز. قم بتنزيله من البوابة:\n\n{0}"),
        (MailKind.LicenceIssued, _) => (
            "Your Watchpoint licence is ready",
            "Hello,\n\nThe licence you asked for is ready. Download it from the portal:\n\n{0}"),
        (MailKind.LicenceRenewed, "fr") => (
            "Une licence Watchpoint a été renouvelée",
            "Bonjour,\n\nLa licence d'un de vos sites a été renouvelée. Un site qui contacte le portail la reçoit de lui-même. Pour les autres, téléchargez-la ici et importez-la sur le site :\n\n{0}"),
        (MailKind.LicenceRenewed, "ar") => (
            "تم تجديد ترخيص Watchpoint",
            "مرحبًا،\n\nتم تجديد ترخيص أحد مواقعك. الموقع الذي يتصل بالبوابة يحصل عليه من تلقاء نفسه. أما المواقع الأخرى فنزّله من هنا واستورده في الموقع:\n\n{0}"),
        (MailKind.LicenceRenewed, _) => (
            "A Watchpoint licence was renewed",
            "Hello,\n\nThe licence of one of your sites was renewed. A site that contacts the portal gets it by itself. For the others, download it here and import it at the site:\n\n{0}"),
        (MailKind.RenewalDue, "fr") => (
            "Des licences Watchpoint arrivent à échéance",
            "Bonjour,\n\nL'abonnement ou le support de ces sites se termine bientôt :\n\n{1}\n\nDemandez le renouvellement à votre partenaire ou à notre service commercial. Les sites et leurs licences :\n\n{0}\n\nVous pouvez désactiver ces messages dans votre compte du portail."),
        (MailKind.RenewalDue, "ar") => (
            "تراخيص Watchpoint تقترب من نهايتها",
            "مرحبًا،\n\nينتهي قريبًا اشتراك هذه المواقع أو دعمها:\n\n{1}\n\nاطلب التجديد من شريكك أو من قسم المبيعات لدينا. المواقع وتراخيصها:\n\n{0}\n\nيمكنك إيقاف هذه الرسائل من حسابك في البوابة."),
        (MailKind.RenewalDue, _) => (
            "Watchpoint licences end soon",
            "Hello,\n\nThe subscription or the support of these sites ends soon:\n\n{1}\n\nAsk your partner or our sales team for the renewal. The sites and their licences:\n\n{0}\n\nYou can turn these messages off in your account of the portal."),
        (_, "fr") => (
            "Nouveau mot de passe du portail de licences Watchpoint",
            "Bonjour,\n\nChoisissez un nouveau mot de passe avec ce lien, valable 24 heures :\n\n{0}\n\nSi vous ne l'avez pas demandé, ignorez ce message : votre mot de passe reste inchangé."),
        (_, "ar") => (
            "كلمة مرور جديدة لبوابة تراخيص Watchpoint",
            "مرحبًا،\n\nاختر كلمة مرور جديدة من خلال هذا الرابط الصالح لمدة 24 ساعة:\n\n{0}\n\nإذا لم تطلب ذلك فتجاهل هذه الرسالة، وستبقى كلمة المرور كما هي."),
        _ => (
            "New password for the Watchpoint licensing portal",
            "Hello,\n\nChoose a new password with this link, valid for 24 hours:\n\n{0}\n\nIf you did not ask for it, ignore this message: your password stays as it is."),
    };
}
