using System.Runtime.InteropServices;
using System.Text.Json;
using PiAgent.Events;

namespace PiAgent.RunWorker;

/// <summary>
/// The per-Run tree (docs/run-worker.md invariant 5 — provisioning is internal): input.json v2
/// plus the writable directories the agent container mounts (/workspace /session /logs /spool),
/// chowned to the container's uid — uid mapping between the app-host container and the host has
/// no managed API, so chown goes through libc; best-effort on non-root runtimes (macOS dev/test
/// hosts fail with EPERM and log; the deployed app-host container runs as root and succeeds).
/// </summary>
public static class RunTree
{
    public const string WorkspaceDirName = "workspace";

    /// <summary>
    /// The provisioning key (ADR-0009): the Run GUID when the input carries one, the numeric
    /// run id for legacy (pre-guid) rows. A numeric id is only unique per event-log era
    /// while the tree outlives eras — the GUID restores global uniqueness (issue #71: a
    /// fresh-era run remapped provisioning onto a previous era's run tree). The single
    /// derivation every provisioning identity keys on: tree dir, container, label, PI_RUN_ID.
    /// </summary>
    public static string ProvisioningKey(long runId, RunInput input) =>
        input.RunGuid ?? runId.ToString();

    /// <summary>The run tree's directory name for the provisioning key above.</summary>
    public static string DirName(long runId, RunInput input) =>
        $"run-{ProvisioningKey(runId, input)}";

    public static string Ensure(string root, long runId, long containerUserId, RunInput input)
    {
        var runDir = Path.Combine(root, DirName(runId, input));
        var workspace = Path.Combine(runDir, WorkspaceDirName);
        Directory.CreateDirectory(workspace);
        var logs = Directory.CreateDirectory(Path.Combine(runDir, "logs"));
        // a reprovision means the previous attempt never settled (else this Run would not be
        // scheduled again) — its undelivered spool entries belong to a dead attempt. Entries
        // written before the session-id fix carry no sessionId and would slip past the
        // callback guard, so the wipe happens at the source, not in the guard (docs/run-session-id.md
        // "Instance-scoped callbacks", fix B). The .terminal-delivered marker lives here too.
        var spoolPath = Path.Combine(runDir, "spool");
        if (Directory.Exists(spoolPath))
            Directory.Delete(spoolPath, recursive: true);
        var spool = Directory.CreateDirectory(spoolPath);
        var session = Directory.CreateDirectory(Path.Combine(runDir, "session"));

        File.WriteAllText(
            Path.Combine(runDir, "input.json"),
            JsonSerializer.Serialize(input, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        MakeWritableByContainerUser(containerUserId, workspace, logs.FullName, spool.FullName, session.FullName);
        return runDir;
    }

    private static void MakeWritableByContainerUser(long uid, params string[] paths)
    {
        if (OperatingSystem.IsWindows())
            return; // dev-only convenience; the compose stack always runs on unix
        foreach (var path in paths)
        {
            if (chown(path, (uint)uid, (uint)uid) != 0)
                Console.Error.WriteLine(
                    $"run-tree: chown({path}, {uid}) failed (errno {Marshal.GetLastWin32Error()}) — " +
                    "non-root dev/test runtime; the deployed app-host container (root) succeeds");
        }
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "chown")]
    private static extern int chown(string path, uint owner, uint group);
}
