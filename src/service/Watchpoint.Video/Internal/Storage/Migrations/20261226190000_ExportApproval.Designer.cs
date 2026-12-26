#pragma warning disable IDE0005

using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchpoint.Video.Internal.Storage.Migrations;

[DbContext(typeof(VideoPostgresDbContext))]
[Migration("20261226190000_ExportApproval")]
internal sealed partial class ExportApproval
{
    /// <inheritdoc />
    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
#pragma warning disable 612, 618
        modelBuilder
            .HasDefaultSchema("wp_video")
            .HasAnnotation("ProductVersion", "10.0.14")
            .HasAnnotation("Relational:MaxIdentifierLength", 63);

#pragma warning restore 612, 618
    }
}
