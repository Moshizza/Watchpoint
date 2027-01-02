namespace Watchpoint.Scripting.Contracts;

/// <summary>The error codes of scripting (SCR §13).</summary>
public static class ScriptErrors
{
    /// <summary>The handler threw (or the top-level code did).</summary>
    public const string ScriptError = "scr.script.error";

    /// <summary>An invocation of a replaced version did not finish within the drain time.</summary>
    public const string Terminated = "scr.script.terminated";

    /// <summary>The script is suspended after too many failures.</summary>
    public const string Suspended = "scr.script.suspended";

    /// <summary>An invocation used up its CPU time.</summary>
    public const string LimitCpu = "scr.limit.cpu";

    /// <summary>The isolate went over its heap.</summary>
    public const string LimitHeap = "scr.limit.heap";

    /// <summary>Too many active timers.</summary>
    public const string LimitTimers = "scr.limit.timers";

    /// <summary>Too many pending API calls.</summary>
    public const string LimitPending = "scr.limit.pending";

    /// <summary>The invocation queue of the script is full.</summary>
    public const string LimitQueue = "scr.limit.queue";

    /// <summary>Too many runs of scripts followed from one another: the next one is not started.</summary>
    public const string LimitChain = "scr.limit.chain";

    /// <summary>What happened was older than the script still wants: it is not started for it.</summary>
    public const string EventStale = "scr.event.stale";

    /// <summary>The version that runs now has no such handler: a call that waited for it starts nothing.</summary>
    public const string NoHandler = "scr.script.no_handler";

    /// <summary>The script raises too many alarms (args <c>max</c>, within a minute).</summary>
    public const string LimitAlarms = "scr.limit.alarms";

    /// <summary>The script emits too many events (args <c>max</c>, within a minute).</summary>
    public const string LimitEvents = "scr.limit.events";

    /// <summary>The payload of an event is larger than it may be (args <c>kilobytes</c>). Nothing was emitted.</summary>
    public const string LimitEventSize = "scr.limit.event_size";

    /// <summary>The script sends too many messages to other scripts (args <c>max</c>, within a minute).</summary>
    public const string LimitMessages = "scr.limit.messages";

    /// <summary>The payload of a message is larger than it may be (args <c>kilobytes</c>). Nobody got it.</summary>
    public const string LimitMessageSize = "scr.limit.message_size";

    /// <summary>The script sends too many notifications (args <c>max</c>, within a minute).</summary>
    public const string LimitNotifications = "scr.limit.notifications";

    /// <summary>None of those the script named can get a notification: no address, switched off, or an empty group.</summary>
    public const string NotifyNobody = "scr.notify.nobody";

    /// <summary>A payload (argument, result, API call) over 1 MiB.</summary>
    public const string PayloadTooLarge = "scr.payload.too_large";

    /// <summary>An import of something other than the script's files, site libraries, bundled utilities and <c>watchpoint</c>.</summary>
    public const string ModuleNotAllowed = "scr.module.not_allowed";

    /// <summary>The script host is not running (or the script is not deployed).</summary>
    public const string HostUnavailable = "scr.host.unavailable";

    /// <summary>Another script has the key (args <c>key</c>).</summary>
    public const string KeyDuplicate = "scr.key.duplicate";

    /// <summary>Others name an event that the script would declare no more (args <c>events</c>, <c>count</c>, <c>references</c>).</summary>
    public const string EventInUse = "scr.event.in_use";

    /// <summary>The user cannot be the identity of a script (args <c>reason</c>: <c>not_found</c>, <c>not_script</c>, <c>reserved</c>, <c>disabled</c>).</summary>
    public const string IdentityUnusable = "scr.identity.unusable";

    /// <summary>Who publishes may not let this identity act (args <c>identity</c>, <c>permission</c>, <c>reason</c>).</summary>
    public const string IdentityDelegation = "scr.identity.not_delegable";

    /// <summary>A file has a name that no import can name (args <c>name</c>).</summary>
    public const string DocumentFileName = "scr.document.file_name";

    /// <summary>A file is TypeScript, which the server does not compile yet (T8.05).</summary>
    public const string DocumentTypeScript = "scr.document.typescript";

    /// <summary>The entry is not one of the files (args <c>name</c>).</summary>
    public const string DocumentEntryMissing = "scr.document.entry_missing";

    /// <summary>The script has too many files, or they are too large together (args <c>files</c>, <c>kilobytes</c>).</summary>
    public const string DocumentTooLarge = "scr.document.too_large";

    /// <summary>The site has no <c>opt.scripting</c> licence feature.</summary>
    public const string LicenceMissing = "scr.licence.missing";

    /// <summary>The API has no such method (or no gateway is installed).</summary>
    public const string ApiUnknownMethod = "scr.api.unknown_method";

    /// <summary>Invalid arguments of an API call or deployment.</summary>
    public const string ApiInvalidArguments = "scr.api.invalid_arguments";

    /// <summary>The identity of the script may not do this (permission or target).</summary>
    public const string ApiForbidden = "scr.api.forbidden";

    /// <summary>The log did not say in time whether what was asked for is done: it may still happen, and another call asks for it a second time.</summary>
    public const string ApiNotConfirmed = "scr.api.not_confirmed";

    /// <summary>An automation did not end in the time the script waits for it (args <c>seconds</c>). Its run goes on.</summary>
    public const string ApiTimeout = "scr.api.timeout";

    /// <summary>The identity does not exist, is no script user, or is switched off.</summary>
    public const string ApiIdentityUnusable = "scr.api.identity_unusable";

    /// <summary>A device, place, tag or calendar with this name or id does not exist, or the identity may not see it.</summary>
    public const string ApiNotFound = "scr.api.not_found";

    /// <summary>A name that fits more than one thing.</summary>
    public const string ApiAmbiguousName = "scr.api.ambiguous_name";

    /// <summary>More results than one call gives out.</summary>
    public const string ApiTooManyResults = "scr.api.too_many_results";

    /// <summary>Too many starts of automations in a minute (args <c>max</c>).</summary>
    public const string LimitAutomations = "scr.limit.automations";

    /// <summary>The script has as many devices of its own as it may (args <c>max</c>).</summary>
    public const string LimitDevices = "scr.limit.devices";

    /// <summary>The script defines and removes devices too often (args <c>max</c>, within a minute).</summary>
    public const string LimitDeviceChanges = "scr.limit.device_changes";

    /// <summary>The script sets values of its devices too often (args <c>max</c>, within a minute).</summary>
    public const string LimitDeviceValues = "scr.limit.device_values";

    /// <summary>The script has a device with this id and another type (args <c>id</c>, <c>type</c>: the one it has).</summary>
    public const string VirtualOtherType = "scr.virtual.other_type";

    /// <summary>Others name a device of the script that would go with it (args <c>count</c>, <c>references</c>).</summary>
    public const string VirtualInUse = "scr.virtual.in_use";

    /// <summary>Too many API calls in a short time.</summary>
    public const string LimitCalls = "scr.limit.calls";

    /// <summary>Too many HTTP requests in a minute, or at once (args <c>max</c>, <c>pending</c>).</summary>
    public const string LimitHttp = "scr.limit.http";

    /// <summary>The address is not one of the HTTP entries of the script.</summary>
    public const string HttpEndpointNotAllowed = "scr.http.endpoint_not_allowed";

    /// <summary>The entry does not allow this method (args <c>method</c>).</summary>
    public const string HttpMethodNotAllowed = "scr.http.method_not_allowed";

    /// <summary>The script may not set this header (args <c>header</c>).</summary>
    public const string HttpHeaderNotAllowed = "scr.http.header_not_allowed";

    /// <summary>The name leads to an address that scripts never reach.</summary>
    public const string HttpAddressNotAllowed = "scr.http.address_not_allowed";

    /// <summary>There was no whole answer in time (args <c>seconds</c>).</summary>
    public const string HttpTimeout = "scr.http.timeout";

    /// <summary>The request failed before there was an answer. What went wrong is in the log of the node only.</summary>
    public const string HttpFailed = "scr.http.failed";

    /// <summary>The address of an entry is not a plain https address.</summary>
    public const string EndpointAddress = "scr.endpoint.address";

    /// <summary>A header of an entry cannot be sent, or Watchpoint sets it itself (args <c>header</c>).</summary>
    public const string EndpointHeader = "scr.endpoint.header";

    /// <summary>A header that carries a secret is given as an ordinary value (args <c>header</c>).</summary>
    public const string EndpointHeaderSecret = "scr.endpoint.header_secret";

    /// <summary>The secret of a header is too short, or cannot be sent (args <c>header</c>, <c>min</c>).</summary>
    public const string EndpointSecretUnusable = "scr.endpoint.secret_unusable";

    /// <summary>The certificate authority or the pin cannot be read.</summary>
    public const string EndpointTls = "scr.endpoint.tls";

    /// <summary>What the script stores would be more than it may have (args <c>megabytes</c>). Nothing was written.</summary>
    public const string LimitStorage = "scr.limit.storage";

    /// <summary>One value is larger than a stored one may be (args <c>kilobytes</c>). Nothing was written.</summary>
    public const string LimitStorageValue = "scr.limit.storage_value";

    /// <summary>The script that runs has no webhook of this name, or does not run (args <c>hook</c>).</summary>
    public const string HookNotRegistered = "scr.hook.not_registered";

    /// <summary>The same request was taken before, and there is no answer to it yet.</summary>
    public const string HookRunning = "scr.hook.running";

    /// <summary>The handler took longer than the sender waits. What it does goes on.</summary>
    public const string HookTimeout = "scr.hook.timeout";

    /// <summary>The handler returned something that is no answer, or too much.</summary>
    public const string HookAnswerInvalid = "scr.hook.answer_invalid";
}
