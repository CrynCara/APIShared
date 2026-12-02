using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace APIShared.Workshop
{
    internal static class WorkshopInstallation
    {
        internal static string StateRoot(string game) => WorkshopPaths.Inside(game, "_APIShared/Workshop");

        internal static string ReceiptPath(string game, ulong id) => WorkshopPaths.Inside(StateRoot(game), "Receipts/" + id.ToString(CultureInfo.InvariantCulture) + ".json");
        internal static string CurrentHash(string path) => File.Exists(path) ? WorkshopInventory.Hash(path) : "missing";
        internal static WorkshopReceipt ReadReceipt(string game, ulong id)
        {
            string path = ReceiptPath(game, id);
            if (!File.Exists(path)) return null;
            var receipt = WorkshopPackageCodec.Receipt(File.ReadAllText(path));
            if (WorkshopPackageCodec.Id(receipt.WorkshopId) != id) throw new InvalidDataException("Receipt ID mismatch.");
            return receipt;
        }
        internal static IEnumerable<WorkshopReceipt> Receipts(string game, ulong exceptId = 0)
        {
            string directory = WorkshopPaths.Inside(StateRoot(game), "Receipts");
            if (!Directory.Exists(directory)) yield break;
            foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
            {
                if (exceptId != 0 && Path.GetFileNameWithoutExtension(path) == exceptId.ToString(CultureInfo.InvariantCulture)) continue;
                WorkshopPaths.CheckLinks(path);
                var receipt = WorkshopPackageCodec.Receipt(File.ReadAllText(path));
                if (Path.GetFileNameWithoutExtension(path) != receipt.WorkshopId) throw new InvalidDataException("Receipt filename mismatch.");
                yield return receipt;
            }
        }
        internal static WorkshopInstallPlan Prepare(string owner, string game, ulong id, string source, WorkshopAction action)
        {
            if (id == 0) throw new ArgumentException("A Steam Workshop ID is required.");
            if (!Enum.IsDefined(typeof(WorkshopAction), action)) throw new ArgumentException("Unknown Workshop action.");
            game = Path.GetFullPath(game); WorkshopPaths.CheckLinks(game);
            var warnings = new List<string>();
            WorkshopReceipt previous = null;
            try { previous = ReadReceipt(game, id); }
            catch (InvalidDataException) { if (action == WorkshopAction.Remove || action == WorkshopAction.Update) throw; warnings.Add("Invalid receipt: the installation replaces the package folders completely; files not kept by the package are removed."); }
            WorkshopPackage package = null; string hash = null;
            if (action != WorkshopAction.Remove)
            {
                source = Path.GetFullPath(source);
                string manifest = WorkshopPaths.Inside(source, WorkshopPackage.ManifestFileName);
                package = WorkshopPackageCodec.Read(File.ReadAllText(manifest)); WorkshopPaths.Verify(package, source); hash = CurrentHash(manifest);
                if (previous != null && previous.PackageId != package.PackageId) throw new InvalidDataException("Subscribed package identity changed.");
                if (previous != null)
                {
                    int order = WorkshopPackageCodec.Version(package.Version).CompareTo(WorkshopPackageCodec.Version(previous.Version));
                    if (action == WorkshopAction.Install || action == WorkshopAction.Update && order <= 0 || action == WorkshopAction.Downgrade && order >= 0)
                        throw new InvalidOperationException("Use Update for a newer release, Reinstall for an explicit replacement, or Downgrade for an older release.");
                }
                else if (action == WorkshopAction.Update || action == WorkshopAction.Downgrade) throw new InvalidOperationException("No valid installation receipt.");

                AssertOwnership(game, id, package);
            }
            else if (previous == null) throw new InvalidOperationException("No valid receipt to remove.");
            var plan = new WorkshopInstallPlan {
                Owner = owner, GameRoot = game, Source = source, Package = package, Previous = previous,
                ManifestHash = hash, ReceiptHash = CurrentHash(ReceiptPath(game, id)), OperationId = Guid.NewGuid().ToString("N"),
                WorkshopId = id, Action = action, PackageId = package?.PackageId ?? previous.PackageId,
                Version = package?.Version ?? previous.Version, Diagnostics = warnings.AsReadOnly()
            };
            plan.Files = package?.Files ?? new WorkshopFile[0];
            var moves = NestedRoots(plan);
            plan.NestedRootEvidence = moves.Select(move => move.SourceInfoHash + ":" + move.ParentEvidenceHash).ToArray();
            if (moves.Any(move => move.SourceInfoHash != "missing"))
                warnings.Add("The owned nested mod folders will move to separate plugin roots. Files selected by the new keep lists move with them.");
            plan.RemovedFiles = Removed(plan).ToList().AsReadOnly();
            return plan;
        }
        internal static IReadOnlyList<Install.InstallNestedRoot> NestedRoots(WorkshopInstallPlan plan)
        {
            var moves = new List<Install.InstallNestedRoot>();
            if (plan.Package == null || plan.Package.NestedRootMigrations.Count == 0) return moves;
            var prior = plan.Previous?.Files ?? Array.Empty<WorkshopFile>();
            var ownedRoots = new HashSet<string>(prior.Select(file => WorkshopStaging.PluginRoot(file.Path)), StringComparer.OrdinalIgnoreCase);
            string payload = WorkshopPaths.Inside(plan.Source, "Payload");
            var legacyEvidence = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var migration in plan.Package.NestedRootMigrations)
            {
                string target = WorkshopPaths.Inside(plan.GameRoot, migration.Target);
                string source = WorkshopPaths.Inside(plan.GameRoot, migration.Source);
                string parent = WorkshopPaths.ContainingPluginRoot(migration.Source);
                string local = migration.Source.Substring(parent.Length + 1);
                if (Install.InstallKeep.Read(WorkshopPaths.Inside(payload, parent)).Any(entry =>
                    entry.Path.Equals(local, StringComparison.OrdinalIgnoreCase) ||
                    entry.Path.StartsWith(local + "/", StringComparison.OrdinalIgnoreCase) ||
                    entry.Folder && local.StartsWith(entry.Path + "/", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Move keep entries for the old nested folder to its new root: " + migration.Source);
                string evidenceHash = "";
                bool sourceExists = Directory.Exists(source);
                if (File.Exists(source) || sourceExists && ownedRoots.Contains(migration.Target))
                    throw WorkshopDiagnostics.Blocked("Both layouts exist or the old plugin directory is occupied: " + migration.Source);
                if (ownedRoots.Contains(migration.Target)) continue;
                if (Directory.Exists(target) || File.Exists(target))
                    throw WorkshopDiagnostics.Blocked("An independent or unreceipted folder already exists: " + migration.Target);
                string infoHash = "missing";
                if (sourceExists)
                {
                    if (plan.Previous == null && plan.ReceiptHash != "missing")
                        throw WorkshopDiagnostics.Blocked("The existing receipt is unreadable. The old plugin folders cannot be migrated safely.");
                    string childInfo = migration.Source + "/info.json";
                    string info = WorkshopPaths.Inside(plan.GameRoot, childInfo);
                    infoHash = CurrentHash(info);
                    var manifest = File.Exists(info) ? WorkshopPackageCodec.Object(APIShared.Internal.DependencyFreeJson.Parse(File.ReadAllText(info))) : null;
                    string guid = migration.Target.Substring(migration.Target.LastIndexOf('/') + 1);
                    if (manifest == null || WorkshopPackageCodec.Text(manifest, "GUID") != guid)
                        throw WorkshopDiagnostics.Blocked("Unexpected or missing mod identity in " + childInfo + ".");
                    if (plan.Previous == null)
                    {
                        if (!legacyEvidence.TryGetValue(parent, out evidenceHash))
                        {
                            evidenceHash = VerifyLegacyRoot(plan, payload, parent);
                            legacyEvidence.Add(parent, evidenceHash);
                        }
                    }
                    else if (!prior.Any(file => file.Path == childInfo && file.Sha256 == infoHash) ||
                             !plan.Previous.ModGuids.Contains(guid, StringComparer.Ordinal))
                        throw WorkshopDiagnostics.Blocked("The installed receipt does not own the nested mod folder: " + migration.Source);
                }
                moves.Add(new Install.InstallNestedRoot(migration.Source, migration.Target, infoHash, evidenceHash));
            }
            return moves;
        }

        private static string VerifyLegacyRoot(WorkshopInstallPlan plan, string payload, string root)
        {
            string directory = WorkshopPaths.Inside(plan.GameRoot, root);
            string hostInfo = root + "/info.json";
            string hash = CurrentHash(WorkshopPaths.Inside(plan.GameRoot, hostInfo));
            var releases = plan.Package.LegacyReleases.Where(release =>
                release.Files.Any(file => file.Path == hostInfo && file.Sha256 == hash)).ToArray();
            if (releases.Length == 0)
                throw WorkshopDiagnostics.Blocked("No verified older delivery owns the unreceipted parent folder: " + root);
            var nested = plan.Package.NestedRootMigrations.Where(move => WorkshopPaths.ContainingPluginRoot(move.Source) == root)
                .ToDictionary(move => move.Source.Substring(root.Length + 1) + "/", move => WorkshopPaths.Inside(payload, move.Target), StringComparer.OrdinalIgnoreCase);
            var known = plan.Package.LegacyReleases.SelectMany(release => release.Files).ToLookup(file => file.Path, StringComparer.Ordinal);
            var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string evidence = Install.InstallNestedRoot.ParentEvidence(directory, WorkshopPaths.Inside(payload, root), nested, (local, actual) => {
                string file = root + "/" + local;
                if (actual != null && !known[file].Any(entry => entry.Sha256 == actual))
                    throw WorkshopDiagnostics.Blocked("The unreceipted parent folder contains an unknown or changed file: " + file);
                current.Add(file);
            });
            if (!releases.Any(release => release.Files.Where(file => file.Path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                    .All(file => current.Contains(file.Path))))
                throw WorkshopDiagnostics.Blocked("The unreceipted parent folder does not match a complete audited delivery: " + root);
            return evidence;
        }

        internal static void AssertOwnership(string game, ulong id, WorkshopPackage package)
        {
            foreach (var other in Receipts(game, id))
            {
                if (WorkshopPackageCodec.Id(other.WorkshopId) == id) continue;
                if (other.PackageId.Equals(package.PackageId, StringComparison.OrdinalIgnoreCase) || other.ModGuids.Intersect(package.ModGuids, StringComparer.OrdinalIgnoreCase).Any() || other.Files.Any(f => package.Roots.Any(root => f.Path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))))
                    throw WorkshopDiagnostics.Blocked("Another installed Workshop item owns this package or plugin folder.");
            }
        }
        // Preview of what an applied plan removes: the swap replaces whole plugin folders, so
        // every file in the affected roots that the new package neither delivers nor keeps
        // (apishared-keep.txt) disappears; a removal deletes the roots completely, and so does an
        // update for roots the new version no longer ships.
        internal static IEnumerable<string> Removed(WorkshopInstallPlan plan)
        {
            var roots = plan.Package == null
                ? plan.Previous.Files.Select(file => WorkshopStaging.PluginRoot(file.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : plan.Package.Roots.Concat(WorkshopStaging.DroppedRoots(plan)).ToList();
            var delivered = new HashSet<string>(plan.Package?.Files.Select(x => x.Path) ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (string root in roots.OrderBy(x => x, StringComparer.Ordinal))
            {
                string target = WorkshopPaths.Inside(plan.GameRoot, root);
                if (!Directory.Exists(target)) continue;
                var keep = plan.Package == null ? new List<Install.InstallKeep.Entry>()
                    : Install.InstallKeep.Read(WorkshopPaths.Inside(WorkshopPaths.Inside(plan.Source, "Payload"), root));
                foreach (string relative in Install.InstallTree.Files(target))
                {
                    string path = root + "/" + relative;
                    if (delivered.Contains(path) || Install.InstallKeep.Covers(keep, relative)) continue;
                    yield return path;
                }
            }
        }
    }
}
