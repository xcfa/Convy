using Convy.Infrastructure.Helpers;
using Convy.Services.Placement;
using Microsoft.Extensions.Logging;

namespace Convy.Services.Linking
{
    /// <summary>The result of linking an item's files into its destination.</summary>
    /// <param name="NewlyLinked">
    /// Source paths (relative to the save path) that should now be recorded as linked (freshly
    /// linked, or found already present on disk and only needing a record).
    /// </param>
    /// <param name="Missing">Files (relative to the save path) whose source wasn't there.</param>
    /// <param name="AllLinked">
    /// <c>true</c> when every file is now linked (nothing missing, no link failure).
    /// </param>
    /// <param name="Errors">Messages of failed link attempts.</param>
    public readonly record struct LinkOutcome(
        IReadOnlyList<string> NewlyLinked, IReadOnlyList<string> Missing, bool AllLinked, IReadOnlyList<string> Errors)
    {
        /// <summary>How many files' sources weren't there.</summary>
        public int MissingSources => Missing.Count;
    }

    /// <summary>
    /// Pure linking logic over an <see cref="IFileLinker"/>: hard-links the given files
    /// into their destination (skipping ones already present on disk). The caller decides
    /// which files still need linking; this has no dependency on a downloader or the
    /// database, so it is straightforward to unit-test with a fake linker.
    /// </summary>
    public sealed class FileLinkingService
    {
        private readonly IFileLinker _linker;
        private readonly ILogger<FileLinkingService> _logger;

        public FileLinkingService(IFileLinker linker, ILogger<FileLinkingService> logger)
        {
            _linker = linker;
            _logger = logger;
        }

        /// <summary>Links each file to the same relative path under <paramref name="targetPath"/>.</summary>
        public LinkOutcome LinkFiles(
            string savePath,
            string targetPath,
            IEnumerable<string> fileNames) =>
            LinkPlanned(savePath, PlacementPlanner.PlanLinks(fileNames, targetPath, stripRoot: null));

        /// <summary>Creates the planned hard links; sources are relative to <paramref name="savePath"/>.</summary>
        public LinkOutcome LinkPlanned(string savePath, IEnumerable<PlannedLink> links) =>
            PlacePlanned(savePath, links, _linker.Link, "link", "Linked", requireSameFile: true);

        /// <summary>
        /// Stages the planned files using copy-on-write reflinks with copy fallback so seeding
        /// files are isolated from in-place modification; sources are relative to <paramref name="savePath"/>.
        /// </summary>
        public LinkOutcome StagePlanned(string savePath, IEnumerable<PlannedLink> links) =>
            PlacePlanned(savePath, links, _linker.CloneOrCopy, "stage", "Staged", requireSameFile: false);

        private LinkOutcome PlacePlanned(
            string savePath,
            IEnumerable<PlannedLink> links,
            Action<string, string> place,
            string verb,
            string pastTense,
            bool requireSameFile)
        {
            var newlyLinked = new List<string>();
            var errors = new List<string>();
            var missing = new List<string>();
            var allLinked = true;

            foreach (var (name, dest) in links)
            {
                var source = Path.Combine(savePath, name);

                // Already on disk but not recorded (e.g. a crash between placing and
                // saving). For hard links, verify the destination refers to the same file
                // as source; for isolated staged copies/reflinks, record directly.
                if (_linker.Exists(dest))
                {
                    if (!requireSameFile || _linker.IsSameFile(source, dest))
                    {
                        _logger.LogWarning("Destination already exists, recording without {Verb}ing: {Destination}", verb, dest);
                        newlyLinked.Add(name);
                    }
                    else
                    {
                        _logger.LogError(
                            "Destination collision for {Source} -> {Destination}: existing file does not match source.",
                            source, dest);
                        errors.Add($"Destination already exists and does not match source '{source}': '{dest}'.");
                        allLinked = false;
                    }

                    continue;
                }

                if (!_linker.Exists(source))
                {
                    _logger.LogWarning("Cannot {Verb} {Source}: the file is not there.", verb, source);
                    missing.Add(name);
                    allLinked = false;
                    continue;
                }

                try
                {
                    place(source, dest);
                    newlyLinked.Add(name);
                    _logger.LogInformation("{PastTense} {Source} -> {Dest}", pastTense, source, dest);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to {Verb} {Source} -> {Dest}; will retry.", verb, source, dest);
                    errors.Add(ex.Message);
                    allLinked = false;
                }
            }

            return new LinkOutcome(newlyLinked, missing, allLinked, errors);
        }
    }
}
