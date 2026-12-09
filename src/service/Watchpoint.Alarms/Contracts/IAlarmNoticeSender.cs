using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Contracts;

/// <summary>Delivers a notice to one session (spec ALM §8: popups are <c>Notice</c> messages to targeted sessions). The host implements it over the live hub; the default drops notices.</summary>
public interface IAlarmNoticeSender
{
    /// <summary>Sends a notice to a session.</summary>
    /// <param name="session">The session.</param>
    /// <param name="notice">The notice (<c>alarm.popup</c>).</param>
    void Send(SessionId session, NoticeMessage notice);
}
