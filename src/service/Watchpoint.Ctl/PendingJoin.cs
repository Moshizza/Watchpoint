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

    private readonly string _gone = Path.Combine(data, "join.done");

    private string PlanPath => Path.Combine(Folder, "plan.json");

    public JoinPlan? Read() => File.Exists(PlanPath) ? JsonSerializer.Deserialize<JoinPlan>(File.ReadAllBytes(PlanPath), JsonSerializerOptions.Web) : null;

    /// <summary>An empty folder that no other account can read, before the first secret is written to it.</summary>
    /// <exception cref="CtlException">The rights cannot be set.</exception>
    public void Create()
    {
        Discard();
        if (OperatingSystem.IsWindows())
        {
            // The data folder of a node that was never started can still have the rights of the folder above it.
            Directory.CreateDirectory(Folder);
            WindowsRights.Restrict(Folder);
        }
        else
        {
            Directory.CreateDirectory(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>One step ends it: a folder is not deleted in one, and half of it would be taken for a join that is not finished.</summary>
    public void Discard()
    {
        if (Directory.Exists(_gone))
        {
            Directory.Delete(_gone, recursive: true);
        }

        if (Directory.Exists(Folder))
        {
            Directory.Move(Folder, _gone);
            Directory.Delete(_gone, recursive: true);
        }
    }

    public void Write(JoinPlan plan) => Replace(PlanPath, JsonSerializer.Serialize(plan, JsonSerializerOptions.Web), null);

    /// <summary>Puts everything in its place; what is there already from an earlier time is left alone.</summary>
    /// <param name="plan">The plan.</param>
    public void Finish(JoinPlan plan)
    {
        foreach (var name in new[] { "secrets", "certs" })
        {
            var from = Path.Combine(Folder, name);
            if (Directory.Exists(from))
            {
                if (OperatingSystem.IsWindows())
                {
                    WindowsRights.Restrict(from);
                }

                GiveToOwnerOf(data, from);
                Directory.Move(from, Path.Combine(data, name));
            }
        }

        // What is new belongs to the account of the service, the owner of the data folder; what was there keeps its owner.
        if (!Directory.Exists(natsStore))
        {
            Directory.CreateDirectory(natsStore);
            GiveToOwnerOf(data, natsStore);
        }

        // Before the list that makes it a member: its server begins without a part of the event log and gets it with the third one (CLU §4.5).
        Replace(Path.Combine(natsStore, "without-log"), string.Empty, natsStore);
        var peers = Path.Combine(natsStore, "peers.json");
        Replace(peers, JsonSerializer.Serialize(plan.Peers, JsonSerializerOptions.Web), File.Exists(peers) ? peers : natsStore);
        var exists = File.Exists(configPath);
        Replace(configPath, Merge(exists ? File.ReadAllText(configPath) : "{}", plan), exists ? configPath : data);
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

    /// <summary>Replaces a file in one step.</summary>
    /// <param name="path">The file.</param>
    /// <param name="text">Its text.</param>
    /// <param name="ownerOf">Whose owner and group it gets, when root writes it.</param>
    private static void Replace(string path, string text, string? ownerOf)
    {
        // Another name each time, and never one that is there: what appeared meanwhile is not written to.
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = File.Exists(path) ? File.GetUnixFileMode(path) : UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }

            if (ownerOf is not null)
            {
                GiveToOwnerOf(ownerOf, temp);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    /// <summary>Root writes the files, the service account reads them. Windows: the rights say it.</summary>
    internal static void GiveToOwnerOf(string reference, string path)
    {
        if (OperatingSystem.IsWindows() || !Environment.IsPrivilegedProcess)
        {
            return;
        }

        var tool = File.Exists("/usr/bin/chown") ? "/usr/bin/chown" : "/bin/chown";
        using var chown = Process.Start(new ProcessStartInfo(tool, ["-R", "--reference=" + reference, "--", path]) { UseShellExecute = false })!;
        chown.WaitForExit();
        if (chown.ExitCode != 0)
        {
            throw new CtlException($"{path} could not be given to the owner of {reference}. Then: wpctl cluster join --continue");
        }
    }
}
