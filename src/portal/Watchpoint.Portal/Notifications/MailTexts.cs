namespace Watchpoint.Portal.Notifications;

internal enum MailKind
{
    Invitation,
    PasswordForgotten,
}

/// <summary>The texts of the portal's e-mails in the languages of the portal; <c>{0}</c> is the link.</summary>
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
