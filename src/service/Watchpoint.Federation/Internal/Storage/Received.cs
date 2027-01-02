using Microsoft.EntityFrameworkCore;

namespace Watchpoint.Federation.Internal.Storage;

/// <summary>What a central has from its children (spec FED §11): each row names the link it came over. Times are those of the site it comes from.</summary>
internal static class Received
{
    public static void Build(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CursorRecord>(b =>
        {
            b.ToTable("link_cursors");
            b.HasKey(e => new { e.LinkId, e.Log });
            b.Property(e => e.LinkId).HasColumnName("link_id");
            b.Property(e => e.Log).HasColumnName("log");
            b.Property(e => e.Incarnation).HasColumnName("incarnation").IsRequired();
            b.Property(e => e.Position).HasColumnName("position");
            b.Property(e => e.Behind).HasColumnName("behind");
            b.Property(e => e.At).HasColumnName("at");
            b.Property(e => e.Lost).HasColumnName("lost");
            b.Property(e => e.LostAt).HasColumnName("lost_at");
            b.Property(e => e.Skipped).HasColumnName("skipped");
            b.HasOne<LinkRecord>().WithMany().HasForeignKey(e => e.LinkId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<ChildSiteRecord>(b =>
        {
            b.ToTable("fed_sites");
            b.HasKey(e => new { e.LinkId, e.SiteId });
            b.Property(e => e.LinkId).HasColumnName("link_id");
            b.Property(e => e.SiteId).HasColumnName("site_id");
            b.Property(e => e.Health).HasColumnName("health");
            b.Property(e => e.HealthSet).HasColumnName("health_set");
            b.Property(e => e.PersonalDays).HasColumnName("personal_days");
            b.HasOne<LinkRecord>().WithMany().HasForeignKey(e => e.LinkId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<ReceivedAlarm>(b =>
        {
            Row(b, "fed_alarms");
            b.Property(e => e.Log).HasColumnName("log").IsRequired();
            b.Property(e => e.Set).HasColumnName("set_no");
            b.Property(e => e.Open).HasColumnName("open");
            b.Property(e => e.Held).HasColumnName("held");
            b.Property(e => e.Left).HasColumnName("left_sight");
            b.Property(e => e.State).HasColumnName("state");
            b.Property(e => e.Priority).HasColumnName("priority");
            b.Property(e => e.DeviceId).HasColumnName("device_id");
            b.Property(e => e.RaisedAt).HasColumnName("raised_at");
            b.Property(e => e.ChangedAt).HasColumnName("changed_at");
            b.HasIndex(e => new { e.Priority, e.RaisedAt }).HasFilter("open");
            b.HasIndex(e => e.RaisedAt);
        });
        modelBuilder.Entity<ReceivedEvent>(b =>
        {
            Row(b, "fed_events");
            b.Property(e => e.At).HasColumnName("at");
            b.Property(e => e.Kind).HasColumnName("kind").IsRequired();
            b.Property(e => e.Category).HasColumnName("category");
            b.Property(e => e.Severity).HasColumnName("severity");
            b.Property(e => e.DeviceId).HasColumnName("device_id");
            b.Property(e => e.LocationId).HasColumnName("location_id");
            b.HasIndex(e => new { e.At, e.Id });
            b.HasIndex(e => new { e.SiteId, e.At });
        });
        modelBuilder.Entity<ReceivedState>(b =>
        {
            Row(b, "fed_states");
            b.Property(e => e.Set).HasColumnName("set_no");
            b.Property(e => e.Overall).HasColumnName("overall");
            b.Property(e => e.UpdatedAt).HasColumnName("updated_at");
        });
        modelBuilder.Entity<ReceivedDevice>(b =>
        {
            Row(b, "fed_devices");
            b.Property(e => e.Set).HasColumnName("set_no");
            b.Property(e => e.Name).HasColumnName("name").IsRequired();
            b.Property(e => e.TypeId).HasColumnName("type_id").IsRequired();
            b.Property(e => e.LocationId).HasColumnName("location_id");
            b.HasIndex(e => new { e.SiteId, e.LocationId });
        });
        modelBuilder.Entity<ReceivedLocation>(b =>
        {
            Row(b, "fed_locations");
            b.Property(e => e.Set).HasColumnName("set_no");
            b.Property(e => e.ParentId).HasColumnName("parent_id");
        });

        void Row<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<T> b, string table)
            where T : ReceivedRow
        {
            b.ToTable(table);
            b.HasKey(e => new { e.LinkId, e.Id });
            b.Property(e => e.LinkId).HasColumnName("link_id");
            b.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            b.Property(e => e.SiteId).HasColumnName("site_id");
            b.Property(e => e.Personal).HasColumnName("personal");
            b.Property(e => e.Document).HasColumnName("document").IsRequired();
            b.HasOne<LinkRecord>().WithMany().HasForeignKey(e => e.LinkId).OnDelete(DeleteBehavior.Cascade);
        }
    }
}

/// <summary>Where a central is in a log of a child, stored with what it brought.</summary>
internal sealed class CursorRecord
{
    public Guid LinkId { get; set; }

    public string Log { get; set; } = string.Empty;

    public string Incarnation { get; set; } = string.Empty;

    public long Position { get; set; }

    /// <summary>How many records the child had after this place when it said so.</summary>
    public long Behind { get; set; }

    /// <summary>When the newest record that came was written.</summary>
    public DateTimeOffset? At { get; set; }

    /// <summary>How many records the child had no more when this site was ready for them.</summary>
    public long Lost { get; set; }

    public DateTimeOffset? LostAt { get; set; }

    /// <summary>How many events were left out because of the limit of the link.</summary>
    public long Skipped { get; set; }
}

/// <summary>A site whose data came over a link.</summary>
internal sealed class ChildSiteRecord
{
    public Guid LinkId { get; set; }

    public Guid SiteId { get; set; }

    public string? Health { get; set; }

    public long HealthSet { get; set; }

    /// <summary>How many days that site keeps personal data.</summary>
    public int? PersonalDays { get; set; }
}

internal abstract class ReceivedRow
{
    public Guid LinkId { get; set; }

    /// <summary>The id at the site it comes from.</summary>
    public Guid Id { get; set; }

    public Guid SiteId { get; set; }

    /// <summary>Whether there is personal data in the document.</summary>
    public bool Personal { get; set; }

    /// <summary>The JSON document as the child sent it, as text: a document may hold what <c>jsonb</c> does not take.</summary>
    public string Document { get; set; } = string.Empty;
}

/// <summary>Something of which the child says from time to time what all there is.</summary>
internal interface IInSet
{
    /// <summary>Gets or sets the last set it was in.</summary>
    long Set { get; set; }
}

internal sealed class ReceivedAlarm : ReceivedRow, IInSet
{
    /// <summary>The log of the child that it is from: each has sets of its own.</summary>
    public string Log { get; set; } = string.Empty;

    public long Set { get; set; }

    public bool Open { get; set; }

    /// <summary>It was open in a record of the past, and the child has not caught up yet: nobody is shown it as open.</summary>
    public bool Held { get; set; }

    /// <summary>It is not closed there, but the link does not see it any more.</summary>
    public bool Left { get; set; }

    public short State { get; set; }

    public int Priority { get; set; }

    public Guid? DeviceId { get; set; }

    public DateTimeOffset RaisedAt { get; set; }

    public DateTimeOffset ChangedAt { get; set; }
}

internal sealed class ReceivedEvent : ReceivedRow
{
    public DateTimeOffset At { get; set; }

    public string Kind { get; set; } = string.Empty;

    public short Category { get; set; }

    public short Severity { get; set; }

    public Guid? DeviceId { get; set; }

    public Guid? LocationId { get; set; }
}

internal sealed class ReceivedState : ReceivedRow, IInSet
{
    public long Set { get; set; }

    public short Overall { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class ReceivedDevice : ReceivedRow, IInSet
{
    public long Set { get; set; }

    public string Name { get; set; } = string.Empty;

    public string TypeId { get; set; } = string.Empty;

    public Guid LocationId { get; set; }
}

internal sealed class ReceivedLocation : ReceivedRow, IInSet
{
    public long Set { get; set; }

    public Guid? ParentId { get; set; }
}
