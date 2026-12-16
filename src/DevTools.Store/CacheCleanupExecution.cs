using DevTools.Providers;

namespace DevTools.Store;

/// <summary>Runs reviewed package-cache cleanup under the store lock and records every step in the audit log.</summary>
public static class CacheCleanupExecution
{
    public static CacheCleanupResult Apply(SqliteStore store, bool confirmed, string? planToken,
        CacheCleanupContext? context = null, IProcessRunner? runner = null, ICacheTrash? trash = null,
        CancellationToken cancellationToken = default)
    {
        using var operationLock = store.TryAcquireScanLock();
        if (operationLock is null) return new(false, planToken ?? "", [], "Another operation is using this index.");
        if (!confirmed) return new(false, planToken ?? "", [], "Refusing to clean package caches without --yes.");

        var effectiveContext = context ?? new CacheCleanupContext();
        var effectiveRunner = runner ?? ProcessRunner.Shared;
        var effectiveTrash = trash ?? (effectiveContext.TrashAvailable ? new PlatformCacheTrash(effectiveRunner) : null);
        var token = planToken ?? "";
        return CacheCleanup.Apply(planToken, effectiveContext, effectiveRunner, effectiveTrash,
            (action, target, detail, outcome, reversible) => store.AppendAudit(new AuditEntry
            {
                PlanId = token,
                Action = action,
                Target = target,
                Detail = detail,
                Outcome = outcome,
                Reversible = reversible
            }), cancellationToken);
    }
}

/// <summary>Uses the same per-platform trash mechanisms as artifact pruning.</summary>
public sealed class PlatformCacheTrash(IProcessRunner runner) : ICacheTrash
{
    public void Move(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            MacTrash.Shared.Move(path);
            return;
        }

        var gio = PathSolver.Which("gio")
            ?? throw new IOException("Recoverable deletion is unavailable: gio was not found.");
        var result = runner.Run(gio, ["trash", "--", path], TimeSpan.FromMinutes(2));
        if (!result.Succeeded) throw new IOException(result.Error ?? result.Combined.Trim());
    }
}
