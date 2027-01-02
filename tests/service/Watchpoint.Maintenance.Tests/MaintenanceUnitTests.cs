using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Maintenance.Tests;

/// <summary>Unit tests of the maintenance module (spec MNT §11, MNT-U-001…020).</summary>
[Trait("layer", "U")]
[Trait("spec", "MNT")]
public sealed class MaintenanceUnitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MNT_U_001_Start_validation_permission_reason_expected_end_bounds()
    {
        using var h = new MaintenanceHarness();
        var actor = h.Users.Add("Alice", administrator: true);
        var now = h.Clock.GetUtcNow();

        var preview = await h.Service.PreviewImpactAsync(MaintenanceScope.Site, actor, Ct);
        preview.TryGetValue(out var impact, out _).ShouldBeTrue();

        var blankReason = new StartMaintenanceRequest(MaintenanceScope.Site, "   ", now.AddHours(1), ImpactConfirmationToken: impact.ConfirmationToken);
        (await h.Service.StartAsync(blankReason, actor, Ct)).TryGetValue(out _, out var reasonError).ShouldBeFalse();
        reasonError.Code.Value.ShouldBe("maintenance.reason_required");

        var tooSoon = new StartMaintenanceRequest(MaintenanceScope.Site, "Planned upgrade", now.AddMinutes(1), ImpactConfirmationToken: impact.ConfirmationToken);
        (await h.Service.StartAsync(tooSoon, actor, Ct)).TryGetValue(out _, out var soonError).ShouldBeFalse();
        soonError.Code.Value.ShouldBe("maintenance.expected_end_invalid");

        var tooFar = new StartMaintenanceRequest(MaintenanceScope.Site, "Planned upgrade", now.AddDays(31), ImpactConfirmationToken: impact.ConfirmationToken);
        (await h.Service.StartAsync(tooFar, actor, Ct)).TryGetValue(out _, out var farError).ShouldBeFalse();
        farError.Code.Value.ShouldBe("maintenance.expected_end_invalid");

        // Permission (config.maintenance) is enforced on the mapped endpoint, not re-checked by the service: RGT already
        // gates the request before it reaches MaintenanceService (API §5.2). Verify the endpoint carries exactly that.
        var app = WebApplication.CreateBuilder().Build();
        app.MapMaintenanceEndpoints();
        var start = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == "/api/v1/maintenance" && e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()!.HttpMethods.Contains("POST"));
        start.Metadata.GetMetadata<PermissionRequirement>()!.Permission.Value.ShouldBe("config.maintenance");
    }

    [Fact]
    public async Task MNT_U_002_Confirmation_token_required_bound_to_actor_and_scope_expires()
    {
        using var h = new MaintenanceHarness();
        var alice = h.Users.Add("Alice", administrator: true);
        var bob = h.Users.Add("Bob", administrator: true);
        var buildingA = h.Registry.AddLocation(null, "Building A");
        var buildingB = h.Registry.AddLocation(null, "Building B");
        var now = h.Clock.GetUtcNow();

        var noToken = new StartMaintenanceRequest(MaintenanceScope.Site, "Planned upgrade", now.AddHours(1));
        (await h.Service.StartAsync(noToken, alice, Ct)).TryGetValue(out _, out var missing).ShouldBeFalse();
        missing.Code.Value.ShouldBe("maintenance.confirmation_required");

        var preview = await h.Service.PreviewImpactAsync(MaintenanceScope.OfLocations([buildingA]), alice, Ct);
        preview.TryGetValue(out var impactA, out _).ShouldBeTrue();

        // Bound to actor: Bob cannot use Alice's token.
        var wrongActor = new StartMaintenanceRequest(MaintenanceScope.OfLocations([buildingA]), "Planned upgrade", now.AddHours(1), ImpactConfirmationToken: impactA.ConfirmationToken);
        (await h.Service.StartAsync(wrongActor, bob, Ct)).TryGetValue(out _, out var wrongActorError).ShouldBeFalse();
        wrongActorError.Code.Value.ShouldBe("maintenance.confirmation_required");

        // Bound to scope: Alice's token for Building A cannot start Building B.
        var wrongScope = new StartMaintenanceRequest(MaintenanceScope.OfLocations([buildingB]), "Planned upgrade", now.AddHours(1), ImpactConfirmationToken: impactA.ConfirmationToken);
        (await h.Service.StartAsync(wrongScope, alice, Ct)).TryGetValue(out _, out var wrongScopeError).ShouldBeFalse();
        wrongScopeError.Code.Value.ShouldBe("maintenance.confirmation_required");

        // Expires after 10 minutes.
        h.Clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        var expired = new StartMaintenanceRequest(MaintenanceScope.OfLocations([buildingA]), "Planned upgrade", h.Clock.GetUtcNow().AddHours(1), ImpactConfirmationToken: impactA.ConfirmationToken);
        (await h.Service.StartAsync(expired, alice, Ct)).TryGetValue(out _, out var expiredError).ShouldBeFalse();
        expiredError.Code.Value.ShouldBe("maintenance.confirmation_required");

        // A fresh token for the same actor and scope works.
        var fresh = await h.Service.PreviewImpactAsync(MaintenanceScope.OfLocations([buildingA]), alice, Ct);
        fresh.TryGetValue(out var impactFresh, out _).ShouldBeTrue();
        var ok = new StartMaintenanceRequest(MaintenanceScope.OfLocations([buildingA]), "Planned upgrade", h.Clock.GetUtcNow().AddHours(1), ImpactConfirmationToken: impactFresh.ConfirmationToken);
        (await h.Service.StartAsync(ok, alice, Ct)).TryGetValue(out _, out _).ShouldBeTrue();
    }

    [Fact]
    public async Task MNT_U_003_Impact_calculation_sessions_users_devices_alarms()
    {
        using var h = new MaintenanceHarness();
        var buildingA = h.Registry.AddLocation(null, "Building A");
        h.Registry.AddDevice(buildingA);
        h.Registry.AddDevice(buildingA);
        var buildingB = h.Registry.AddLocation(null, "Building B");
        h.Registry.AddDevice(buildingB);

        var operator1 = h.Users.Add("Operator One");
        var operator2 = h.Users.Add("Operator Two");
        var admin = h.Users.Add("Admin", administrator: true);
        var exempt = h.Users.Add("Exempt Operator");
        h.Rights.Grant(exempt, "operate.duringMaintenance");
        var configurator = h.Users.Add("Configurator");
        var now = h.Clock.GetUtcNow();

        h.Sessions.Add(operator1, SessionSide.Operation, ClientKind.Web, now);
        h.Sessions.Add(operator2, SessionSide.Operation, ClientKind.Desktop, now);
        h.Sessions.Add(admin, SessionSide.Operation, ClientKind.Web, now);
        h.Sessions.Add(exempt, SessionSide.Operation, ClientKind.Mobile, now);
        h.Sessions.Add(configurator, SessionSide.Configuration, ClientKind.Desktop, now);

        var site = await h.Service.PreviewImpactAsync(MaintenanceScope.Site, admin, Ct);
        site.TryGetValue(out var siteImpact, out _).ShouldBeTrue();
        siteImpact.OperationSessionsToClose.ShouldBe(2); // operator1, operator2 (admin and exempt keep access; configurator is not operation-side)
        siteImpact.UsersLockedOut.Select(u => u.UserId).ShouldBe([operator1, operator2], ignoreOrder: true);
        siteImpact.UsersKeepingAccess.Select(u => u.UserId).ShouldBe([admin, exempt], ignoreOrder: true);
        siteImpact.DevicesAffected.ShouldBe(3);
        siteImpact.OpenAlarmsAffected.ShouldBe(0); // ALM does not exist yet (M4+).
        siteImpact.StillRunning.ShouldNotBeEmpty();
        siteImpact.ConfirmationToken.ShouldNotBeNullOrEmpty();

        var location = await h.Service.PreviewImpactAsync(MaintenanceScope.OfLocations([buildingA]), admin, Ct);
        location.TryGetValue(out var locationImpact, out _).ShouldBeTrue();
        locationImpact.OperationSessionsToClose.ShouldBe(0); // location mode never closes a session (spec MNT §5.1 point 5).
        locationImpact.UsersLockedOut.ShouldBeEmpty();
        locationImpact.DevicesAffected.ShouldBe(2);
    }

    [Fact]
    public async Task MNT_U_004_Overlap_single_sitewide_supersedes_locations_duplicate_location_rejected()
    {
        using var h = new MaintenanceHarness();
        var actor = h.Users.Add("Alice", administrator: true);
        var buildingA = h.Registry.AddLocation(null, "Building A");
        var buildingB = h.Registry.AddLocation(null, "Building B");

        var locationPeriod = await h.StartAsync(MaintenanceScope.OfLocations([buildingA]), actor);

        // Duplicate location start over the same location is rejected.
        var duplicatePreview = await h.Service.PreviewImpactAsync(MaintenanceScope.OfLocations([buildingA]), actor, Ct);
        duplicatePreview.TryGetValue(out var duplicateImpact, out _).ShouldBeTrue();
        var duplicateRequest = new StartMaintenanceRequest(MaintenanceScope.OfLocations([buildingA]), "Also planned", h.Clock.GetUtcNow().AddHours(1), ImpactConfirmationToken: duplicateImpact.ConfirmationToken);
        (await h.Service.StartAsync(duplicateRequest, actor, Ct)).TryGetValue(out _, out var duplicateError).ShouldBeFalse();
        duplicateError.Code.Value.ShouldBe("maintenance.already_active");

        // A different location may start a period of its own.
        var otherLocation = await h.StartAsync(MaintenanceScope.OfLocations([buildingB]), actor);
        otherLocation.IsActive.ShouldBeTrue();

        // Starting a site-wide period supersedes both location periods.
        var sitePeriod = await h.StartAsync(MaintenanceScope.Site, actor);
        sitePeriod.Scope.WholeSite.ShouldBeTrue();
        h.Status.Active.Count(p => p.Scope.WholeSite).ShouldBe(1);
        h.Status.Active.ShouldNotContain(p => !p.Scope.WholeSite);

        // At most one site-wide period: a second site-wide start is rejected.
        var secondSitePreview = await h.Service.PreviewImpactAsync(MaintenanceScope.Site, actor, Ct);
        secondSitePreview.TryGetValue(out var secondSiteImpact, out _).ShouldBeTrue();
        var secondSiteRequest = new StartMaintenanceRequest(MaintenanceScope.Site, "Also planned", h.Clock.GetUtcNow().AddHours(1), ImpactConfirmationToken: secondSiteImpact.ConfirmationToken);
        (await h.Service.StartAsync(secondSiteRequest, actor, Ct)).TryGetValue(out _, out var secondSiteError).ShouldBeFalse();
        secondSiteError.Code.Value.ShouldBe("maintenance.already_active");

        _ = locationPeriod;
    }

    [Fact]
    public async Task MNT_U_005_Sitewide_start_revokes_nonexempt_operation_sessions_only()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var operation = h.Users.Add("Operator");
        var exempt = h.Users.Add("Exempt Operator");
        h.Rights.Grant(exempt, "operate.duringMaintenance");
        var configurator = h.Users.Add("Configurator");
        var now = h.Clock.GetUtcNow();

        var operationSession = h.Sessions.Add(operation, SessionSide.Operation, ClientKind.Web, now);
        var exemptSession = h.Sessions.Add(exempt, SessionSide.Operation, ClientKind.Desktop, now);
        var configSession = h.Sessions.Add(configurator, SessionSide.Configuration, ClientKind.Desktop, now);

        await h.StartAsync(MaintenanceScope.Site, admin);

        h.Sessions.RevokeWhereCalls.Count.ShouldBe(1);
        h.Sessions.RevokeWhereCalls[0].Reason.ShouldBe("maintenance");
        h.Sessions.RevokeWhereCalls[0].Count.ShouldBe(1);
        (await h.Sessions.GetAsync(operationSession, Ct)).IsSuccess.ShouldBeFalse();
        (await h.Sessions.GetAsync(exemptSession, Ct)).IsSuccess.ShouldBeTrue();
        (await h.Sessions.GetAsync(configSession, Ct)).IsSuccess.ShouldBeTrue();

        // Closing("maintenance") on the live hub, ahead of RevokeWhereAsync's own Closing("sessionRevoked").
        h.Live.MaintenanceStartedCalls.ShouldBe(1);
    }

    [Fact]
    public async Task MNT_U_024_Who_starts_a_maintenance_stays_signed_in_and_connected_and_can_come_back_to_end_it()
    {
        using var h = new MaintenanceHarness();
        var starter = h.Users.Add("Starter");
        h.Rights.Grant(starter, "config.maintenance");
        var plain = h.Users.Add("Operator");
        var now = h.Clock.GetUtcNow();
        // The desktop is one session for both sides, opened as operation.
        var starting = h.Sessions.Add(starter, SessionSide.Operation, ClientKind.Desktop, now);
        var operating = h.Sessions.Add(plain, SessionSide.Operation, ClientKind.Desktop, now);
        var configuring = h.Sessions.Add(plain, SessionSide.Configuration, ClientKind.Desktop, now);

        var impact = (await h.Service.PreviewImpactAsync(MaintenanceScope.Site, starter, Ct)).Value;
        impact.OperationSessionsToClose.ShouldBe(1);
        impact.UsersKeepingAccess.ShouldHaveSingleItem().DisplayName.ShouldBe("Starter");
        await h.StartAsync(MaintenanceScope.Site, starter);

        h.Sessions.IsRevoked(starting).ShouldBeFalse();
        h.Live.LosesAccess.ShouldNotBeNull();
        h.Live.LosesAccess(starting).ShouldBeFalse();
        h.Live.LosesAccess(configuring).ShouldBeFalse();
        h.Live.LosesAccess(operating).ShouldBeTrue();
        h.Live.LosesAccess(SessionId.New()).ShouldBeFalse("opened on another node a moment ago: its revocation ends it, if it loses access");
        (await h.Admission.AdmitAsync(h.Users.Get(starter).Value, new ClientContext(ClientKind.Desktop, "inst1"), AdmissionPhase.SignIn, Ct))
            .IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void MNT_U_006_Exempt_administrators_and_duringMaintenance_holders()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var holder = h.Users.Add("Holder");
        h.Rights.Grant(holder, "operate.duringMaintenance");
        var plain = h.Users.Add("Plain");
        var now = h.Clock.GetUtcNow();

        h.Impact.IsExempt(h.Users.Get(admin).Value, now).ShouldBeTrue();
        h.Impact.IsExempt(h.Users.Get(holder).Value, now).ShouldBeTrue();
        h.Impact.IsExempt(h.Users.Get(plain).Value, now).ShouldBeFalse();
    }

    [Fact]
    public async Task MNT_U_007_Admission_refuses_operation_signin_allows_configuration_and_exempt()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var plain = h.Users.Add("Plain");
        var exempt = h.Users.Add("Exempt");
        h.Rights.Grant(exempt, "operate.duringMaintenance");

        // No active period: always allowed.
        (await h.Admission.AdmitAsync(h.Users.Get(plain).Value, new ClientContext(ClientKind.Web, "inst1"), AdmissionPhase.SignIn, Ct)).IsSuccess.ShouldBeTrue();

        await h.StartAsync(MaintenanceScope.Site, admin, reason: "Server upgrade");

        var denied = await h.Admission.AdmitAsync(h.Users.Get(plain).Value, new ClientContext(ClientKind.Web, "inst1"), AdmissionPhase.SignIn, Ct);
        denied.IsSuccess.ShouldBeFalse();
        denied.Error.Code.Value.ShouldBe("maintenance.active");
        denied.Error.Args["reason"].ShouldBe("Server upgrade");
        denied.Error.Args["startedBy"].ShouldBe("Admin");
        denied.Error.Args.ShouldContainKey("expectedEnd");

        // Desktop configuration side is never refused.
        var configurationSide = new ClientContext(ClientKind.Desktop, "inst2", Side: SessionSide.Configuration);
        (await h.Admission.AdmitAsync(h.Users.Get(plain).Value, configurationSide, AdmissionPhase.SignIn, Ct)).IsSuccess.ShouldBeTrue();

        // Exempt users are never refused, even on the operation side.
        (await h.Admission.AdmitAsync(h.Users.Get(exempt).Value, new ClientContext(ClientKind.Web, "inst3"), AdmissionPhase.SignIn, Ct)).IsSuccess.ShouldBeTrue();

        // Refresh is gated the same way as sign-in.
        var refreshDenied = await h.Admission.AdmitAsync(h.Users.Get(plain).Value, new ClientContext(ClientKind.Mobile, "inst4"), AdmissionPhase.Refresh, Ct);
        refreshDenied.IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task MNT_U_008_Location_mode_no_signin_refusal_scope_excludes_subtree_changed_raised()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var plain = h.Users.Add("Plain");
        var buildingA = h.Registry.AddLocation(null, "Building A");
        var floorA1 = h.Registry.AddLocation(buildingA, "A1");
        var deviceInA1 = h.Registry.AddDevice(floorA1);
        var buildingB = h.Registry.AddLocation(null, "Building B");
        var deviceInB = h.Registry.AddDevice(buildingB);

        var raised = 0;
        h.ScopeFilter.Changed += (_, _) => raised++;

        await h.StartAsync(MaintenanceScope.OfLocations([buildingA]), admin);

        raised.ShouldBe(1);
        h.ScopeFilter.Excludes(deviceInA1).ShouldBeTrue(); // nested subtree (A1 under Building A)
        h.ScopeFilter.Excludes(deviceInB).ShouldBeFalse();

        // Location mode never refuses sign-in, even for non-exempt users (spec MNT §5.2).
        (await h.Admission.AdmitAsync(h.Users.Get(plain).Value, new ClientContext(ClientKind.Web, "inst1"), AdmissionPhase.SignIn, Ct)).IsSuccess.ShouldBeTrue();

        // Location mode never closes live connections either (only a whole-site start does).
        h.Live.MaintenanceStartedCalls.ShouldBe(0);
    }

    [Fact]
    public async Task MNT_U_009_Location_mode_suspended_device_reported_for_command_rejection()
    {
        // CMD's own rejection (spec MNT §5.1 point 5: "commands on suspended devices are rejected by CMD with
        // maintenance.active") is wired by the command-authoring module (M3's RGT/CMD), not built here; this test
        // verifies the piece Watchpoint.Maintenance owns: IMaintenanceStatus.IsDeviceSuspended, the predicate that
        // rejection would be based on, and that MaintenanceErrors.Active is the error such a caller should surface.
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var buildingA = h.Registry.AddLocation(null, "Building A");
        var device = h.Registry.AddDevice(buildingA);
        var buildingB = h.Registry.AddLocation(null, "Building B");
        var otherDevice = h.Registry.AddDevice(buildingB);

        h.Status.IsDeviceSuspended(device).ShouldBeFalse();

        var period = await h.StartAsync(MaintenanceScope.OfLocations([buildingA]), admin, reason: "Cabling work");

        h.Status.IsDeviceSuspended(device).ShouldBeTrue();
        h.Status.IsDeviceSuspended(otherDevice).ShouldBeFalse();

        var rejection = MaintenanceErrors.Active(h.Users.Get(admin).Value.DisplayName, period.Reason, period.ExpectedEnd);
        rejection.Code.Value.ShouldBe("maintenance.active");
    }

    [Fact]
    public async Task MNT_U_010_Status_subtree_checks_and_device_lookup()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var site = h.Registry.AddLocation(null, "Site");
        var buildingA = h.Registry.AddLocation(site, "Building A");
        var floorA1 = h.Registry.AddLocation(buildingA, "A1");
        var buildingB = h.Registry.AddLocation(site, "Building B");
        var deviceInA1 = h.Registry.AddDevice(floorA1);
        var deviceInB = h.Registry.AddDevice(buildingB);
        var unknownDevice = DeviceId.New();

        h.Status.IsLocationSuspended(floorA1).ShouldBeFalse();
        h.Status.IsDeviceSuspended(unknownDevice).ShouldBeFalse();

        await h.StartAsync(MaintenanceScope.OfLocations([buildingA]), admin);

        h.Status.IsSiteWide.ShouldBeFalse();
        h.Status.IsLocationSuspended(buildingA).ShouldBeTrue();
        h.Status.IsLocationSuspended(floorA1).ShouldBeTrue(); // descendant of a suspended subtree
        h.Status.IsLocationSuspended(buildingB).ShouldBeFalse();
        h.Status.IsLocationSuspended(site).ShouldBeFalse(); // ancestor of the suspended subtree, not suspended itself
        h.Status.IsDeviceSuspended(deviceInA1).ShouldBeTrue();
        h.Status.IsDeviceSuspended(deviceInB).ShouldBeFalse();
        h.Status.IsDeviceSuspended(unknownDevice).ShouldBeFalse();

        var sitePeriod = await h.StartAsync(MaintenanceScope.Site, admin);
        h.Status.IsSiteWide.ShouldBeTrue();
        h.Status.IsLocationSuspended(buildingB).ShouldBeTrue(); // site-wide suspends everything
        h.Status.IsDeviceSuspended(deviceInB).ShouldBeTrue();
        _ = sitePeriod;
    }

    [Theory]
    [InlineData(MaintenanceNotificationMode.Continue)]
    [InlineData(MaintenanceNotificationMode.Suppress)]
    [InlineData(MaintenanceNotificationMode.CriticalOnly)]
    public async Task MNT_U_011_Notification_mode_exposed(MaintenanceNotificationMode mode)
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);

        var period = await h.StartAsync(MaintenanceScope.Site, admin, notifications: mode);

        period.Notifications.ShouldBe(mode);
        h.Status.Active.Single().Notifications.ShouldBe(mode);
    }

    [Fact]
    public async Task MNT_U_012_Extend_changes_expected_end_and_audits()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var period = await h.StartAsync(MaintenanceScope.Site, admin);
        var newEnd = h.Clock.GetUtcNow().AddHours(2);

        var extended = await h.Service.ExtendAsync(period.Id, newEnd, "Running long", admin, period.Version, Ct);
        extended.TryGetValue(out var extendedPeriod, out _).ShouldBeTrue();
        extendedPeriod.ExpectedEnd.ShouldBe(newEnd);
        extendedPeriod.Version.ShouldBe(period.Version + 1);
        h.Status.Active.Single().ExpectedEnd.ShouldBe(newEnd);
        h.Audit.Records.ShouldContain(r => r.Action.Value == "maintenance.extended" && r.Reason == "Running long");

        // Stale version is rejected.
        (await h.Service.ExtendAsync(period.Id, newEnd.AddHours(1), null, admin, period.Version, Ct)).TryGetValue(out _, out var staleError).ShouldBeFalse();
        staleError.Code.Value.ShouldBe("common.version.conflict");

        // Unknown period.
        (await h.Service.ExtendAsync(Guid.NewGuid(), newEnd, null, admin, 1, Ct)).TryGetValue(out _, out var notFoundError).ShouldBeFalse();
        notFoundError.Code.Value.ShouldBe("maintenance.not_found");

        // Out-of-bounds extension.
        (await h.Service.ExtendAsync(period.Id, h.Clock.GetUtcNow().AddDays(60), null, admin, extendedPeriod.Version, Ct)).TryGetValue(out _, out var boundsError).ShouldBeFalse();
        boundsError.Code.Value.ShouldBe("maintenance.expected_end_invalid");

        // Ended periods cannot be extended.
        var ended = await h.Service.EndAsync(period.Id, admin, Ct);
        ended.TryGetValue(out _, out _).ShouldBeTrue();
        (await h.Service.ExtendAsync(period.Id, newEnd.AddHours(1), null, admin, extendedPeriod.Version, Ct)).TryGetValue(out _, out var endedError).ShouldBeFalse();
        endedError.Code.Value.ShouldBe("maintenance.already_ended");
    }

    [Fact]
    public async Task MNT_U_013_Reminders_fire_at_configured_offsets()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var start = h.Clock.GetUtcNow();
        var period = await h.StartAsync(MaintenanceScope.Site, admin, expectedEnd: start.AddMinutes(20), autoEnd: false);

        using var cts = new CancellationTokenSource();
        await h.Timer.StartAsync(cts.Token);
        await h.Clock.WaitForTimersAsync(1, Ct); // the PeriodicTimer's single underlying timer, created once for its whole lifetime

        h.Clock.AdvanceTo(start.AddMinutes(5)); // 15 minutes left
        await Eventually.UntilAsync(() => h.Events.Published.Any(e =>
            e.Kind == "maintenance.reminder" && e.Payload["id"].AsString() == period.Id.ToString() && e.Payload["minutesLeft"].AsInt() == 15), ct: Ct);

        h.Clock.AdvanceTo(start.AddMinutes(15)); // 5 minutes left
        await Eventually.UntilAsync(() => h.Events.Published.Any(e => e.Kind == "maintenance.reminder" && e.Payload["minutesLeft"].AsInt() == 5), ct: Ct);

        await cts.CancelAsync();
    }

    [Fact]
    public async Task MNT_U_014_Autoend_at_expected_end_overdue_events_when_autoend_off()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);

        var autoEnding = await h.StartAsync(MaintenanceScope.OfLocations([h.Registry.AddLocation(null, "A")]), admin, autoEnd: true, expectedEnd: h.Clock.GetUtcNow().AddMinutes(10));
        h.Clock.AdvanceTo(autoEnding.ExpectedEnd);
        await h.Service.HandleTimeAsync(autoEnding, Ct);
        h.Status.Active.ShouldNotContain(p => p.Id == autoEnding.Id);
        h.Events.Published.ShouldContain(e => e.Kind == "maintenance.ended" && e.Payload["id"].AsString() == autoEnding.Id.ToString() && e.Payload["endReason"].AsString() == nameof(MaintenanceEndReason.AutoEnded));

        var staysOpen = await h.StartAsync(MaintenanceScope.OfLocations([h.Registry.AddLocation(null, "B")]), admin, autoEnd: false, expectedEnd: h.Clock.GetUtcNow().AddMinutes(10));
        h.Clock.AdvanceTo(staysOpen.ExpectedEnd);
        await h.Service.HandleTimeAsync(staysOpen, Ct);
        h.Status.Active.ShouldContain(p => p.Id == staysOpen.Id);
        h.Events.Published.ShouldContain(e => e.Kind == "maintenance.overdue" && e.Payload["id"].AsString() == staysOpen.Id.ToString());
    }

    [Fact]
    public async Task MNT_U_015_Timers_restored_from_database_after_restart()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var period = await h.StartAsync(MaintenanceScope.Site, admin);

        // A fresh in-memory status, as after a process restart: nothing active until restored.
        var freshStatus = new global::Watchpoint.Maintenance.Internal.MaintenanceStatus(h.Registry);
        freshStatus.Active.ShouldBeEmpty();

        var freshService = new global::Watchpoint.Maintenance.Internal.MaintenanceService(
            h.DbFactory, freshStatus, h.Impact, h.Sessions, h.Users, h.Live, h.Events, h.Audit, h.Clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<global::Watchpoint.Maintenance.Internal.MaintenanceService>.Instance);
        await freshService.RestoreAsync(Ct);

        freshStatus.Active.Select(p => p.Id).ShouldContain(period.Id);
        freshStatus.IsSiteWide.ShouldBeTrue();
    }

    [Fact]
    public async Task MNT_U_016_Only_the_holder_of_the_lease_fires_the_timers()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var start = h.Clock.GetUtcNow();
        var first = await h.StartAsync(MaintenanceScope.OfLocations([h.Registry.AddLocation(null, "A")]), admin, autoEnd: true, expectedEnd: start.AddMinutes(10));
        var second = await h.StartAsync(MaintenanceScope.OfLocations([h.Registry.AddLocation(null, "B")]), admin, autoEnd: true, expectedEnd: start.AddMinutes(30));
        bool Ended(MaintenancePeriod p) => h.Events.Published.Any(e => e.Kind == "maintenance.ended" && e.Payload["id"].AsString() == p.Id.ToString());

        using var cts = new CancellationTokenSource();
        await h.Timer.StartAsync(cts.Token);
        await h.Clock.WaitForTimersAsync(1, Ct); // the timer of the ticks
        h.Lease.Asked.ShouldBe(["maintenance-timers"]);
        h.Clock.AdvanceTo(first.ExpectedEnd);
        await Eventually.UntilAsync(() => Ended(first), ct: Ct);

        // Another node has it: nothing is due here any more.
        h.Lease.Lose();
        await Eventually.UntilAsync(() => h.Lease.Asked.Count == 2, ct: Ct);
        h.Clock.AdvanceTo(second.ExpectedEnd.AddMinutes(1));
        Ended(second).ShouldBeFalse();
        h.Status.Active.ShouldHaveSingleItem().Id.ShouldBe(second.Id);

        var timers = h.Clock.TimersCreated;
        h.Lease.Take();
        await h.Clock.WaitForTimersAsync(timers + 1, Ct);
        h.Clock.AdvanceTo(second.ExpectedEnd.AddMinutes(2));
        await Eventually.UntilAsync(() => Ended(second), ct: Ct);
        h.Status.Active.ShouldBeEmpty();
        await cts.CancelAsync();
    }

    [Fact]
    public async Task MNT_U_021_A_node_follows_what_another_one_starts_extends_and_ends()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var guard = h.Users.Add("Guard");
        var b = h.AnotherNode();
        var changes = new List<MaintenancePeriod>();
        b.Status.Changed += c => changes.Add(c.Period);
        var location = h.Registry.AddLocation(null, "A");

        var local = await h.StartAsync(MaintenanceScope.OfLocations([location]), admin);
        await b.Service.ReloadAsync(Ct);
        b.Status.IsLocationSuspended(location).ShouldBeTrue();
        b.Live.MaintenanceStartedCalls.ShouldBe(0, "no session is closed for a location");

        // Site-wide: B closes its connections, and the session it let in before it knew. That fails once, and is made up for.
        var late = b.Sessions.Add(guard, SessionSide.Operation, ClientKind.Web, h.Clock.GetUtcNow());
        var kept = b.Sessions.Add(admin, SessionSide.Operation, ClientKind.Web, h.Clock.GetUtcNow());
        var site = await h.StartAsync(MaintenanceScope.Site, admin);
        b.Sessions.FailOnce = true;
        await Should.ThrowAsync<IOException>(() => b.Service.ReloadAsync(Ct));
        b.Status.IsSiteWide.ShouldBeTrue("in force at once");
        await b.Service.ReloadAsync(Ct);
        b.Sessions.IsRevoked(late).ShouldBeTrue();
        b.Sessions.IsRevoked(kept).ShouldBeFalse();
        b.Status.Active.ShouldHaveSingleItem().Id.ShouldBe(site.Id, "the period of the location was replaced");

        var closed = b.Live.MaintenanceStartedCalls;
        var newEnd = h.Clock.GetUtcNow().AddHours(3);
        var extended = (await h.Service.ExtendAsync(site.Id, newEnd, null, admin, site.Version, Ct)).Value;
        await b.Service.ReloadAsync(Ct);
        await b.Service.ReloadAsync(Ct);
        b.Status.Active.ShouldHaveSingleItem().ExpectedEnd.ShouldBe(newEnd);
        b.Live.MaintenanceStartedCalls.ShouldBe(closed, "an extension closes nothing");

        // B changes what A started. What A read before that does not undo it.
        (await b.Service.ExtendAsync(site.Id, newEnd.AddHours(1), null, admin, site.Version, Ct)).Error.Code.Value.ShouldBe("common.version.conflict");
        (await b.Service.EndAsync(site.Id, admin, Ct)).IsSuccess.ShouldBeTrue();
        await h.Service.ReloadAsync(Ct);
        h.Status.Active.ShouldBeEmpty();
        h.Status.Apply(extended).ShouldBeFalse();
        h.Status.Active.ShouldBeEmpty();
        (await h.Service.EndAsync(site.Id, admin, Ct)).Error.Code.Value.ShouldBe("maintenance.already_ended");
        changes.Select(c => (c.Id, c.IsActive)).ShouldBe([(local.Id, true), (site.Id, true), (local.Id, false), (site.Id, true), (site.Id, false)]);
    }

    [Fact]
    public async Task MNT_U_023_A_period_ended_elsewhere_the_moment_it_is_stored_does_not_stay_in_force()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var b = h.AnotherNode();
        var token = (await h.Service.PreviewImpactAsync(MaintenanceScope.Site, admin, Ct)).Value.ConfirmationToken;
        h.AfterCommit = async () =>
        {
            // The period is stored, and the node that starts it has not put it in force yet.
            h.AfterCommit = null;
            await b.Service.ReloadAsync(Ct);
            (await b.Service.EndAsync(b.Status.Active.ShouldHaveSingleItem().Id, admin, Ct)).IsSuccess.ShouldBeTrue();
            await h.Service.ReloadAsync(Ct);
        };

        var started = await h.Service.StartAsync(new StartMaintenanceRequest(MaintenanceScope.Site, "Core switch", h.Clock.GetUtcNow().AddHours(1), ImpactConfirmationToken: token), admin, Ct);

        started.IsSuccess.ShouldBeTrue();
        h.AfterCommit.ShouldBeNull("the other node was in between");
        h.Status.Active.ShouldBeEmpty();
    }

    [Fact]
    public async Task MNT_U_022_Each_reminder_each_overdue_event_and_the_end_happen_once_for_all_nodes()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var start = h.Clock.GetUtcNow();
        var open = await h.StartAsync(MaintenanceScope.OfLocations([h.Registry.AddLocation(null, "A")]), admin, autoEnd: false, expectedEnd: start.AddMinutes(60));
        var ending = await h.StartAsync(MaintenanceScope.OfLocations([h.Registry.AddLocation(null, "B")]), admin, autoEnd: true, expectedEnd: start.AddMinutes(60));
        var b = h.AnotherNode();
        await b.Service.ReloadAsync(Ct);

        // Both nodes think that the timers are theirs, and B starts again each time and remembers nothing.
        async Task<string[]> AtAsync(int minutes)
        {
            h.Clock.AdvanceTo(start.AddMinutes(minutes));
            var before = h.Events.Published.Count;
            for (var i = 0; i < 2; i++)
            {
                foreach (var service in new[] { h.Service, h.AnotherNode().Service })
                {
                    await service.HandleTimeAsync(open, Ct);
                    await service.HandleTimeAsync(ending, Ct);
                }
            }

            return [.. h.Events.Published.Skip(before).Select(e => (e.Payload["id"].AsString() == open.Id.ToString() ? "open " : "ending ")
                + (e.Payload.TryGetValue("minutesLeft", out var left) ? left.AsInt().ToString(System.Globalization.CultureInfo.InvariantCulture) : e.Kind))];
        }

        (await AtAsync(44)).ShouldBeEmpty();
        (await AtAsync(45)).ShouldBe(["open 15", "ending 15"]);
        (await AtAsync(50)).ShouldBeEmpty();
        (await AtAsync(56)).ShouldBe(["open 5", "ending 5"]);
        (await AtAsync(60)).ShouldBe(["open maintenance.overdue", "ending maintenance.ended"]);
        (await AtAsync(89)).ShouldBeEmpty();
        (await AtAsync(91)).ShouldBe(["open maintenance.overdue"]);

        // Extended on the other node a moment before the end: this one does not know yet, and does not end it.
        var last = await h.StartAsync(MaintenanceScope.OfLocations([h.Registry.AddLocation(null, "C")]), admin, autoEnd: true, expectedEnd: start.AddMinutes(100));
        await b.Service.ReloadAsync(Ct);
        var extended = (await b.Service.ExtendAsync(last.Id, start.AddMinutes(130), null, admin, last.Version, Ct)).Value;
        h.Clock.AdvanceTo(start.AddMinutes(100));
        await h.Service.HandleTimeAsync(last, Ct);
        h.Status.Active.ShouldContain(p => p.Id == last.Id);
        (await h.Service.HistoryAsync(start.AddMinutes(-1), h.Clock.GetUtcNow(), new Watchpoint.Kernel.Paging.PageRequest(10), Ct)).Items.Single(p => p.Id == last.Id).IsActive.ShouldBeTrue();

        // The new end has its own reminders.
        h.Clock.AdvanceTo(start.AddMinutes(115));
        var sent = h.Events.Published.Count;
        await b.Service.HandleTimeAsync(extended, Ct);
        h.Events.Published.Skip(sent).ShouldHaveSingleItem().Payload["minutesLeft"].AsInt().ShouldBe(15);
    }

    [Fact]
    public async Task MNT_U_017_Start_end_publish_changed_system_events_and_audit()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);

        var changes = new List<MaintenancePeriod>();
        h.Status.Changed += c => changes.Add(c.Period);

        var period = await h.StartAsync(MaintenanceScope.Site, admin, reason: "Network migration");

        changes.ShouldContain(p => p.Id == period.Id && p.IsActive);
        h.Events.Published.ShouldContain(e => e.Kind == "maintenance.started"
            && e.Payload["scope"].AsString() == "site" && e.Payload["reason"].AsString() == "Network migration" && e.Payload["startedBy"].AsString() == "Admin");
        h.Audit.Records.ShouldContain(r => r.Action.Value == "maintenance.started" && r.Severity == Watchpoint.Audit.Contracts.AuditSeverity.Sensitive);

        await h.Service.EndAsync(period.Id, admin, Ct);

        changes.ShouldContain(p => p.Id == period.Id && !p.IsActive);
        h.Events.Published.ShouldContain(e => e.Kind == "maintenance.ended" && e.Payload["id"].AsString() == period.Id.ToString() && e.Payload["endReason"].AsString() == nameof(MaintenanceEndReason.Manual));
        h.Audit.Records.ShouldContain(r => r.Action.Value == "maintenance.ended");
    }

    [Fact]
    public async Task MNT_U_025_The_entry_of_the_end_says_why()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        string? Why(MaintenancePeriod p) => h.Audit.Records.Single(r => r.Action.Value == "maintenance.ended" && r.Objects.Single().Id == p.Id).Details!.Value.GetProperty("reason").GetString();

        var byTime = await h.StartAsync(MaintenanceScope.OfLocations([h.Registry.AddLocation(null, "A")]), admin, autoEnd: true, expectedEnd: h.Clock.GetUtcNow().AddMinutes(10));
        h.Clock.AdvanceTo(byTime.ExpectedEnd);
        await h.Service.HandleTimeAsync(byTime, Ct);
        Why(byTime).ShouldBe("autoEnded");
        h.Audit.Records.Single(r => r.Action.Value == "maintenance.ended").Actor.Kind.ShouldBe(Watchpoint.Audit.Contracts.ActorKind.System);

        var byHand = await h.StartAsync(MaintenanceScope.OfLocations([h.Registry.AddLocation(null, "B")]), admin);
        await h.Service.EndAsync(byHand.Id, admin, Ct);
        Why(byHand).ShouldBe("manual");
    }

    [Fact]
    public async Task MNT_U_026_An_audit_that_fails_does_not_stop_the_end_of_a_maintenance()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var period = await h.StartAsync(MaintenanceScope.OfLocations([h.Registry.AddLocation(null, "A")]), admin);
        h.Audit.Fails = true;

        (await h.Service.EndAsync(period.Id, admin, Ct)).IsSuccess.ShouldBeTrue();
        h.Events.Published.ShouldContain(e => e.Kind == "maintenance.ended");
        h.Status.Active.ShouldBeEmpty();
        h.Audit.Records.ShouldNotContain(r => r.Action.Value == "maintenance.ended");
        h.Service.Read().Waiting.ShouldBe(1);

        h.Audit.Fails = false;
        await h.Service.DisposeAsync();
        h.Audit.Records.Count(r => r.Action.Value == "maintenance.ended").ShouldBe(1);
        h.Service.Read().Lost.ShouldBe(0);
    }

    [Fact]
    public async Task MNT_U_027_An_audit_that_fails_does_not_stop_the_start_of_a_maintenance()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        h.Audit.Fails = true;

        var period = await h.StartAsync(MaintenanceScope.OfLocations([h.Registry.AddLocation(null, "A")]), admin);
        h.Status.Active.Select(p => p.Id).ShouldBe([period.Id]);
        h.Events.Published.ShouldContain(e => e.Kind == "maintenance.started");
        h.Service.Read().Waiting.ShouldBe(1);

        h.Audit.Fails = false;
        await h.Service.DisposeAsync();
        var entry = h.Audit.Records.ShouldHaveSingleItem();
        (entry.Action.Value, entry.Actor.Id, entry.Reason).ShouldBe(("maintenance.started", admin.Value, "Planned upgrade"));
    }

    [Fact]
    public async Task MNT_U_028_An_audit_that_fails_does_not_stop_a_maintenance_from_being_extended()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var period = await h.StartAsync(MaintenanceScope.OfLocations([h.Registry.AddLocation(null, "A")]), admin);
        h.Audit.Fails = true;

        var extended = await h.Service.ExtendAsync(period.Id, period.ExpectedEnd.AddHours(1), "Not ready", admin, period.Version, Ct);
        extended.Value.ExpectedEnd.ShouldBe(period.ExpectedEnd.AddHours(1));
        h.Service.Read().Waiting.ShouldBe(1);

        h.Audit.Fails = false;
        await h.Service.DisposeAsync();
        h.Audit.Records.Where(r => r.Action.Value == "maintenance.extended").ShouldHaveSingleItem().Reason.ShouldBe("Not ready");
    }

    [Fact]
    public async Task MNT_U_018_Anonymous_status_endpoint_content_and_rate_limit()
    {
        var app = WebApplication.CreateBuilder().Build();
        app.MapMaintenanceEndpoints();
        var status = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == "/api/v1/system/status");

        // Anonymous (spec MNT §7): the global per-IP limiter (API's RateLimits) already applies to every anonymous
        // request without a bespoke policy, so AllowAnonymous alone is this endpoint's own, correct contribution.
        status.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>().ShouldNotBeNull();
        status.Metadata.GetMetadata<PermissionRequirement>().ShouldBeNull();

        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);

        var noMaintenance = MaintenanceEndpoints_StatusDto(h);
        noMaintenance.Maintenance.ShouldBeNull();

        var period = await h.StartAsync(MaintenanceScope.Site, admin, reason: "Server upgrade");
        var withMaintenance = MaintenanceEndpoints_StatusDto(h);
        withMaintenance.Maintenance.ShouldNotBeNull();
        withMaintenance.Maintenance!.Active.ShouldBeTrue();
        withMaintenance.Maintenance.StartedBy.ShouldBe("Admin");
        withMaintenance.Maintenance.Reason.ShouldBe("Server upgrade");
        withMaintenance.Maintenance.ExpectedEnd.ShouldBe(period.ExpectedEnd);
        withMaintenance.Version.ShouldBe(period.Version);

        static MaintenanceEndpoints.StatusDto MaintenanceEndpoints_StatusDto(MaintenanceHarness h) => MaintenanceEndpoints.StatusDto.Of(h.Status, h.Users);
    }

    [Fact]
    public async Task MNT_U_019_Active_period_payload_has_everything_a_banner_needs()
    {
        // The live push transport (a WP_SYS "system" topic) is PIP/API's own infrastructure and is not built by
        // Watchpoint.Maintenance in M3; this verifies the payload this module produces (MNT §5.5: id, scope, reason,
        // startedBy, expectedEnd) has everything such a topic would relay to a banner.
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var buildingA = h.Registry.AddLocation(null, "Building A");

        var period = await h.StartAsync(MaintenanceScope.OfLocations([buildingA]), admin, reason: "Cabling work");
        var dto = MaintenanceEndpoints.PeriodDto.Of(period);

        dto.Id.ShouldBe(period.Id);
        dto.WholeSite.ShouldBeFalse();
        dto.Locations.ShouldBe([buildingA.Value]);
        dto.Reason.ShouldBe("Cabling work");
        dto.StartedBy.ShouldBe(admin.Value);
        dto.ExpectedEnd.ShouldBe(period.ExpectedEnd);
    }

    [Fact]
    public async Task MNT_U_020_History_query_for_reports()
    {
        using var h = new MaintenanceHarness();
        var admin = h.Users.Add("Admin", administrator: true);
        var from = h.Clock.GetUtcNow();

        var periods = new List<MaintenancePeriod>();
        for (var i = 0; i < 3; i++)
        {
            var location = h.Registry.AddLocation(null, "Loc " + i);
            var period = await h.StartAsync(MaintenanceScope.OfLocations([location]), admin, reason: "Period " + i);
            await h.Service.EndAsync(period.Id, admin, Ct);
            periods.Add(period);
            h.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        var to = h.Clock.GetUtcNow();

        var firstPage = await h.Service.HistoryAsync(from, to, new PageRequest(2), Ct);
        firstPage.Items.Count.ShouldBe(2);
        firstPage.Items[0].StartedAt.ShouldBeGreaterThan(firstPage.Items[1].StartedAt); // newest first
        firstPage.NextCursor.ShouldNotBeNull();

        var secondPage = await h.Service.HistoryAsync(from, to, new PageRequest(2, firstPage.NextCursor), Ct);
        secondPage.Items.Count.ShouldBe(1);
        secondPage.NextCursor.ShouldBeNull();

        var all = firstPage.Items.Concat(secondPage.Items).Select(p => p.Id).ToList();
        all.ShouldBe(periods.Select(p => p.Id).Reverse(), ignoreOrder: false);

        // Outside the range: nothing.
        var outside = await h.Service.HistoryAsync(to.AddDays(1), to.AddDays(2), new PageRequest(10), Ct);
        outside.Items.ShouldBeEmpty();
    }
}
