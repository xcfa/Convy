using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Convy.Data.Entities
{
    /// <summary>
    /// One release of a job started through Convy (by the agent): links the downloader item to
    /// the category and placement wishes (sub-path, file selection) and keeps a unified status.
    /// A job is every entry with the same <see cref="GroupId"/>; most jobs have one entry.
    /// </summary>
    [Index(nameof(Provider), nameof(ItemRef))]
    [Index(nameof(Status))]
    [Index(nameof(GroupId))]
    public class JobEntry
    {
        public int Id { get; set; }

        /// <summary>The job this release belongs to (its public id, <c>j_&lt;GroupId&gt;</c>): the id of its first entry.</summary>
        public int GroupId { get; set; }

        /// <summary>Downloader that owns the item (<c>qbittorrent</c>, <c>slskd</c>).</summary>
        [MaxLength(32)]
        public required string Provider { get; set; }

        /// <summary>Item reference inside the downloader (the info hash for torrents).</summary>
        [MaxLength(1024)]
        public required string ItemRef { get; set; }

        /// <summary>Category id from the configuration (e.g. <c>movies</c>).</summary>
        [MaxLength(64)]
        public required string Category { get; set; }

        /// <summary>Client category of the category (<c>qbittorrent_category</c>); the rules see it as <c>Category</c>.</summary>
        [MaxLength(256)]
        public string? ClientCategory { get; set; }

        /// <summary>Relative directory that replaces the download's root folder on placement.</summary>
        [MaxLength(1024)]
        public string? Subpath { get; set; }

        /// <summary>JSON array of selected paths relative to the result root; <c>null</c> for every file.</summary>
        public string? SelectedFilesJson { get; set; }

        [MaxLength(1024)]
        public required string Title { get; set; }

        public long? SizeBytes { get; set; }

        public int? FileCount { get; set; }

        [MaxLength(64)]
        public string? ResultId { get; set; }

        [MaxLength(128)]
        public string? SourceId { get; set; }

        /// <summary>Page of the release for a human (not the download link), when the source has one.</summary>
        [MaxLength(2048)]
        public string? OriginUrl { get; set; }

        /// <summary>The query variant that found the release.</summary>
        [MaxLength(1024)]
        public string? OriginQuery { get; set; }

        /// <summary>JSON object of source metadata (<c>Dictionary&lt;string, string&gt;</c>); <c>null</c> when none.</summary>
        public string? MetadataJson { get; set; }

        /// <summary>Job status (<c>queued</c>, <c>downloading</c>, …). Concurrency token: writers never overwrite each other.</summary>
        [MaxLength(16)]
        [ConcurrencyCheck]
        public required string Status { get; set; }

        /// <summary>Name of the rule that placed the files (or is expected to).</summary>
        [MaxLength(256)]
        public string? Rule { get; set; }

        /// <summary>Directory the files were placed in (or are expected in).</summary>
        [MaxLength(2048)]
        public string? TargetPath { get; set; }

        [MaxLength(4096)]
        public string? Error { get; set; }

        /// <summary>JSON array of placed file paths relative to <see cref="TargetPath"/>, once completed.</summary>
        public string? PlacedFilesJson { get; set; }

        /// <summary>What an agent should do with the files after the download, from the download request.</summary>
        [MaxLength(8192)]
        public string? Instruction { get; set; }

        /// <summary>The instruction of the rule that matched when the files were handed off for processing.</summary>
        [MaxLength(8192)]
        public string? RuleInstruction { get; set; }

        /// <summary>Where handed-off files belong once processed: the rule's folder (with the sub-path).</summary>
        [MaxLength(2048)]
        public string? Destination { get; set; }

        public int PlacementAttempts { get; set; }

        /// <summary>Downloaded bytes when progress was last observed; drives stall detection.</summary>
        public long LastDownloadedBytes { get; set; }

        public DateTimeOffset LastProgressAt { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }

        public DateTimeOffset? CompletedAt { get; set; }
    }
}
