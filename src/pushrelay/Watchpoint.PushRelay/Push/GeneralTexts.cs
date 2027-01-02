namespace Watchpoint.PushRelay.Push;

/// <summary>The texts that a phone shows when it cannot decrypt the message (spec PSH §3.6). They tell nothing that the relay does not know.</summary>
internal static class GeneralTexts
{
    public static readonly IReadOnlyList<string> Languages = ["en", "fr", "ar"];

    public static string Of(PushKind kind, PushPriority priority, string language) => (kind, priority, language) switch
    {
        (PushKind.Alarm, PushPriority.Critical, "fr") => "Nouvelle alarme critique",
        (PushKind.Alarm, PushPriority.Critical, "ar") => "إنذار حرج جديد",
        (PushKind.Alarm, PushPriority.Critical, _) => "New critical alarm",
        (PushKind.Alarm, _, "fr") => "Nouvelle alarme",
        (PushKind.Alarm, _, "ar") => "إنذار جديد",
        (PushKind.Alarm, _, _) => "New alarm",
        (PushKind.AlarmChanged, _, "fr") => "Une alarme a changé",
        (PushKind.AlarmChanged, _, "ar") => "تغيّر أحد الإنذارات",
        (PushKind.AlarmChanged, _, _) => "An alarm has changed",
        (PushKind.Test, _, "fr") => "Message de test",
        (PushKind.Test, _, "ar") => "رسالة اختبار",
        (PushKind.Test, _, _) => "Test message",
        (_, _, "fr") => "Nouveau message",
        (_, _, "ar") => "رسالة جديدة",
        _ => "New message",
    };
}
