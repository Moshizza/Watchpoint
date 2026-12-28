namespace Watchpoint.IntegrationTests.Api;

/// <summary>What <see cref="OpenApiDocumentTests"/> lets pass: operations of which the document does not say what they answer (spec API §5.7).</summary>
internal static class AnswersToName
{
    /// <summary>Operations that stay without a type, each for its reason.</summary>
    public static readonly IReadOnlyDictionary<string, string> Never = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Types_GetSymbol"] = "an SVG image",
    };

    /// <summary>
    /// Operations that do not name their answer yet (T1.27, #829), by area. The list only gets shorter: a new operation names its answer, and one that
    /// does is taken out.
    /// </summary>
    public static IReadOnlySet<string> NotYet { get; } = Read("""
        AlarmOverrides: Create Delete List Replace
        AlarmRules: Create Delete Get List Problems Replace ScopePreview TestCondition Validate
        AlarmSettings: Get Put
        AlarmTemplates: List
        Alarms: Acknowledge AcknowledgeMany AnswerStep Close Comment Counters Get List Shelve Take Transfer Unshelve
        Audit: Export Get GetVerification Query StartVerification
        Auth: BeginStepUpWebAuthn BeginTotpEnrolment ChangePassword ConfirmTotpEnrolment DesktopSignIn ExchangeOidc GetMe ListOidcProviders
            OidcCallback RefreshTokens SignIn SignOut StartOidc StepUp VerifyMfa
        AutomationRuns: Cancel Get List Pause Resume
        AutomationTasks: Answer List
        Automations: Hook List MakeHookSecret Start Test
        Cluster: GetCluster ListLeases ListPublicNodes
        Commands: Approve Available Cancel Get GetGroup List Reject Request RetryGroup
        Config: Export ExportTable Import ImportTable Settings
        Connections: ApproveUpgradeBatch CancelUpgrade CancelUpgradeBatch CheckUpgrade CreateConnection CreateUpgradeBatch DeleteConnection
            DiscoverConnection DownloadProtocolTrace GetConnection GetDiagnostics GetUpgrade GetUpgradeBatch ListConnectionEvents ListConnections
            ListUpgradeBatches RediscoverConnection RejectUpgradeBatch RestartConnection RunDiagnosticAction StartConnection StartProtocolTrace
            StartUpgrade StopConnection TestConnection UpdateConnection
        ContactVerification: Confirm Start
        Drafts: AddCollaborator AddDiscovered Approve Create Diff Discard Get GetEntry GetObject List Publish Rebase Reject RemoveEntry SetEntry
            Validate
        Events: AddNote Export ExportFile Get Query Types
        Files: Download
        Health: AcknowledgeLogReplacement BuildBundle DownloadBundle Get GetBundle GetThresholds ItemHistory PreviewBundle PutThresholds
            Recommendations
        History: Alarm Alarms Commands
        Hosts: CreatePairingCode DeleteHost GetHost ListHostTimeline ListHosts Pair RestartHost UpdateHost
        IdentityProviders: Create Delete Get List Test Update
        Jobs: CancelJob GetJob
        Licensing: CloseRequest Import Licences RequestFile SubmitRequest
        Locks: Acquire Break Get Release Renew
        Maintenance: End Extend History ListActive PreviewImpact Start Status
        NotificationChannels: Create Delete List Update
        NotificationContacts: Create Delete Get List Update
        NotificationSettings: GetMine SetMine
        NotificationTemplates: Delete List Preview Save
        Notifications: Callback DiscardMessage ListMessages RetryMessage Test
        Packages: DisablePackageVersion EnablePackageVersion GetPackageDocument GetPackageVersion GetSettingsSchema InstallPackage ListPackages
            RemovePackageVersion
        Privacy: Erase Export ExportFile PreviewPurge Search
        Procedures: Create Delete Get List Replace
        ReportSchedules: Delete ListRecipients
        Reports: ListPeople ListPeopleGroups ListRuns Run
        Rights: BeyondGiver Drift Effective GetGrants ListPermissions MyPermissions PutGrants
        RightsCopy: Apply Compare History Preview ReapplyPreview Undo
        Rosters: Create Delete Get List OnDuty Plan Update
        Sessions: ListSessions RevokeSession
        Subscriptions: Create CreateMine Delete DeleteMine List ListMine Update UpdateMine
        Synoptics: ForDevice ForLocation Get List ProcessBackground Symbols Thumbnail Tile Tiles
        System: GetCa GetInfo ListNodes
        UserGroups: Bulk Create Delete Get List Patch
        Users: CreateUser DeleteUser GetLockout GetUser ListUsers ResetMfa ResetPassword Unlock UpdateUser
        Versions: Get GetObject List Rollback
        Video: ApproveExport CancelExport CreateBookmark GetCapabilities GetExport GetTimeline ListExportApprovals ListExports ListGateways
            ListPresets MoveCamera RejectExport RequestExport RequestLive RequestPlayback RequestPtz TakeRecordedSnapshot TakeSnapshot
        Workstations: CreateEnrolmentCode Enroll KioskExitCheck ListWorkstations RevokeWorkstation
        """);

    private static HashSet<string> Read(string text)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var area = string.Empty;
        foreach (var word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.EndsWith(':'))
            {
                area = word[..^1];
            }
            else
            {
                names.Add($"{area}_{word}");
            }
        }

        return names;
    }
}
