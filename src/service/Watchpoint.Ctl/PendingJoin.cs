using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Cluster.Contracts;

namespace Watchpoint.Ctl;

/// <summary>What a node joins with; no secret.</summary>
/// <param name="NodeId">Its id.</param>
/// <param name="SiteId">The site.</param>
/// <param name="Settings">The settings it takes over, by key.</param>
/// <param name="Routes">The event log servers of the others.</param>
/// <param name="Peers">The known nodes, itself included.</param>
internal sealed record JoinPlan(Guid NodeId, Guid SiteId, IReadOnlyDictionary<string, string> Settings, IReadOnlyList<string> Routes, IReadOnlyList<ClusterPeer> Peers);

/// <summary>
/// <c>&lt;Data&gt;/join.pending</c>: everything a node got, before any of it is in its place (spec CLU §4.5). <c>plan.json</c> is written last, so a folder
/// with it is complete; it goes last too, so a join that is cut off while it is put in place is finished by <c>--continue</c>. The host does not start
/// while it exists.
/// </summary>
internal sealed class PendingJoin(string data, string natsStore, string configPath)
{
    private static readonly JsonSerializerOptions _indented = new(JsonSerializerOptions.Web) { WriteIndented = true };

    /// <summary>Gets the folder; it has the layout of a data folder.</summary>
    public string Folder { get; } = Path.Combine(data, "join.pending");

    private string PlanPath => Path.Combine(Folder, "plan.json");

    public JoinPlan? Read() => File.Exists(PlanPath) ? JsonSerializer.Deserialize<JoinPlan>(File.ReadAllBytes(PlanPath), JsonSerializerOptions.Web) : null;

    /// <summary>An empty folder for this account only.</summary>
    public void Create()
    {
        Discard();
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(Folder);
        }
        else
        {
            Directory.CreateDirectory(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public void Discard()
    {
        if (Directory.Exists(Folder))
        {
            Directory.Delete(Folder, recursive: true);
        }
    }

    public void Write(JoinPlan plan) => Replace(PlanPath, JsonSerializer.Serialize(plan, JsonSerializerOptions.Web));

    /// <summary>Puts everything in its place; what is there already from an earlier time is left alone.</summary>
    /// <param name="plan">The plan.</param>
    public void Finish(JoinPlan plan)
    {
        foreach (var name in new[] { "secrets", "certs" })
        {
            var from = Path.Combine(Folder, name);
            if (Directory.Exists(from))
            {
                Directory.Move(from, Path.Combine(data, name));
            }
        }

        Directory.CreateDirectory(natsStore);
        Replace(Path.Combine(natsStore, "peers.json"), JsonSerializer.Serialize(plan.Peers, JsonSerializerOptions.Web));
        Replace(configPath, Merge(File.Exists(configPath) ? File.ReadAllText(configPath) : "{}", plan));
        GiveToOwnerOf(data, [Path.Combine(data, "secrets"), Path.Combine(data, "certs"), natsStore, configPath]);
        Discard();
    }

    /// <summary>The settings of the node with those of the cluster: its own database is not used any more, everything else stays.</summary>
    internal static string Merge(string config, JoinPlan plan)
    {
        var root = JsonNode.Parse(config, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject ?? [];
        Section(root, "Node")["Id"] = plan.NodeId.ToString("D");
        Section(root, "Site")["Id"] = plan.SiteId.ToString("D");
        Section(root, "Cluster")["Enabled"] = true;
        var nats = Section(root, "Nats");
        nats["Mode"] = "Bundled";
        nats["Routes"] = new JsonArray([.. plan.Routes.Select(r => (JsonNode)r)]);

        // The others know its server by the node id.
        foreach (var key in nats.Select(p => p.Key).Where(k => k.Equals("ServerName", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            nats.Remove(key);
        }

        foreach (var key in root.Select(p => p.Key).Where(k => k.Equals("Database", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            root.Remove(key);
        }

        foreach (var (key, value) in plan.Settings)
        {
            var parts = key.Split(':');
            var section = parts[..^1].Aggregate(root, Section);
            section[parts[^1]] = value;
        }

        return root.ToJsonString(_indented);
    }

    /// <summary>A section whatever the case of its name, as the settings are read.</summary>
    private static JsonObject Section(JsonObject parent, string name)
    {
        var key = parent.Select(p => p.Key).FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name;
        if (parent[key] is not JsonObject section)
        {
            parent[key] = section = [];
        }

        return section;
    }

    private static void Replace(string path, string text)
    {
        var temp = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(temp);
            options.UnixCreateMode = File.Exists(path) ? File.GetUnixFileMode(path) : UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temp, options))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
            stream.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Root writes the files, the service account reads them: they get the owner of the data folder. Windows: they inherit its rights.</summary>
    private static void GiveToOwnerOf(string folder, IReadOnlyList<string> paths)
    {
        if (OperatingSystem.IsWindows() || !Environment.IsPrivilegedProcess)
        {
            return;
        }

        using var chown = Process.Start(new ProcessStartInfo("chown", ["-R", "--reference=" + folder, "--", .. paths]) { UseShellExecute = false })!;
        chown.WaitForExit();
        if (chown.ExitCode != 0)
        {
            throw new CtlException("The files could not be given to the account of the service (the owner of the data folder). Run wpctl cluster join --continue again.");
        }
    }
}
