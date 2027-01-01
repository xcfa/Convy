using System.Text.Json;
using Convy.Services.Downloads;
using Convy.Services.Jobs;
using Convy.Services.Webhooks;

namespace Convy.Services.Tests;

public class JobStateTests
{
    private static JobRecord Release(int id, string title, JobStatus status, string? path = null, string? rule = "music",
        IReadOnlyList<string>? placed = null, string? error = null) => new()
    {
        Id = id,
        GroupId = 7,
        Provider = DownloadProviders.Slskd,
        ItemRef = title,
        Category = "music",
        Title = title,
        Status = status,
        Rule = rule,
        TargetPath = path,
        SizeBytes = 100,
        FileCount = 10,
        PlacedFiles = placed,
        Error = error,
    };

    [Theory]
    [InlineData("downloading,queued,completed", JobStatus.Downloading)]
    [InlineData("downloading,handed_off", JobStatus.Downloading)]
    [InlineData("stalled,queued", JobStatus.Stalled)]
    [InlineData("queued,placing", JobStatus.Queued)]
    [InlineData("placing,completed", JobStatus.Placing)]
    [InlineData("placing,handed_off", JobStatus.Placing)]
    [InlineData("processing,handed_off", JobStatus.Processing)]
    [InlineData("processing,completed", JobStatus.Processing)]
    [InlineData("handed_off,completed", JobStatus.HandedOff)]
    [InlineData("failed,downloading", JobStatus.Downloading)]
    [InlineData("completed,failed,cancelled", JobStatus.Failed)]
    [InlineData("failed,processing_failed", JobStatus.Failed)]
    [InlineData("completed,processing_failed", JobStatus.ProcessingFailed)]
    [InlineData("cancelled,processing_failed", JobStatus.ProcessingFailed)]
    [InlineData("completed,cancelled", JobStatus.Cancelled)]
    [InlineData("completed,completed", JobStatus.Completed)]
    [InlineData("queued", JobStatus.Queued)]
    public void CombinesTheStatusesOfTheReleases(string statuses, JobStatus expected)
    {
        Assert.Equal(expected, JobState.Combine(statuses.Split(',').Select(JobStatusNames.Parse)));
    }

    [Fact]
    public void StatusHelpersClassifyPostProcessingAndTerminalStates()
    {
        Assert.Equal("handed_off", JobStatus.HandedOff.ToName());
        Assert.Equal("processing", JobStatus.Processing.ToName());
        Assert.Equal("processing_failed", JobStatus.ProcessingFailed.ToName());

        Assert.True(JobStatus.HandedOff.IsPostProcessing());
        Assert.True(JobStatus.Processing.IsPostProcessing());
        Assert.False(JobStatus.ProcessingFailed.IsPostProcessing());

        Assert.False(JobStatus.HandedOff.IsTerminal());
        Assert.False(JobStatus.Processing.IsTerminal());
        Assert.True(JobStatus.ProcessingFailed.IsTerminal());
        Assert.True(JobStatus.HandedOff.IsDownloadFinished());
        Assert.True(JobStatus.Processing.IsDownloadFinished());
        Assert.True(JobStatus.ProcessingFailed.IsDownloadFinished());
    }

    [Theory]
    [InlineData(new[] { "/data/media/music/A/2003 - X", "/data/media/music/A/2006 - Y" }, "/data/media/music/A")]
    [InlineData(new[] { "/data/media/music/A/X", "/data/media/music/B/Y" }, "/data/media/music")]
    [InlineData(new[] { "/data/media/music/A/X", "/data/media/music/A/X/" }, "/data/media/music/A/X")]
    [InlineData(new[] { "/data/one", "/srv/two" }, "/")]
    public void CommonDirectoryIsTheDeepestSharedFolder(string[] paths, string expected)
    {
        Assert.Equal(expected, JobState.CommonDirectory(paths));
        Assert.Null(JobState.CommonDirectory([null, ""]));
    }

    [Fact]
    public void CombinesTitlePathRuleSizeFilesAndErrors()
    {
        var job = JobState.From([
            Release(8, "The Open Door", JobStatus.Failed, "/m/Evanescence/2006 - The Open Door", error: "peer offline"),
            Release(7, "Fallen", JobStatus.Completed, "/m/Evanescence/2003 - Fallen", placed: ["01.mp3", "CD2/01.mp3"]),
        ]);

        Assert.Equal("j_7", job.JobId);
        Assert.Equal(["Fallen", "The Open Door"], job.Releases.Select(r => r.Title));
        Assert.Equal("Fallen (+1 more)", job.Title);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal("/m/Evanescence", job.TargetPath);
        Assert.Equal("music", job.Rule);
        Assert.Equal(200, job.SizeBytes);
        Assert.Equal(20, job.FileCount);
        Assert.Equal(["2003 - Fallen/01.mp3", "2003 - Fallen/CD2/01.mp3"], job.PlacedFiles);
        Assert.Equal("The Open Door: peer offline", job.Error);
    }

    [Fact]
    public void ASingleReleaseKeepsItsOwnValues()
    {
        var job = JobState.From([Release(7, "Fallen", JobStatus.Completed, "/m/Evanescence/2003 - Fallen", placed: ["01.mp3"], error: "x")]);

        Assert.Equal("Fallen", job.Title);
        Assert.Equal("/m/Evanescence/2003 - Fallen", job.TargetPath);
        Assert.Equal(["01.mp3"], job.PlacedFiles);
        Assert.Equal("x", job.Error);
    }

    [Fact]
    public void WebhookBodyListsTheReleasesAndEveryRule()
    {
        var job = JobState.From([
            Release(7, "Fallen", JobStatus.Completed, "/m/A/X", placed: ["01.mp3"]),
            Release(8, "Soundtrack", JobStatus.Completed, "/m/OST/Y", rule: "soundtracks", placed: ["01.mp3"]),
        ]);

        var webhookEvent = WebhookJobEvents.ToEvent(new JobStatusChange(job, JobStatus.Placing));
        var json = JsonSerializer.SerializeToElement(webhookEvent.Payload);

        Assert.Equal(["music", "soundtracks"], webhookEvent.RuleNames);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("rule").ValueKind);
        Assert.Equal("/m", json.GetProperty("path").GetString());
        Assert.Equal(["A/X/01.mp3", "OST/Y/01.mp3"], json.GetProperty("files").EnumerateArray().Select(f => f.GetString()));
        var releases = json.GetProperty("releases").EnumerateArray().ToList();
        Assert.Equal(["Fallen", "Soundtrack"], releases.Select(r => r.GetProperty("title").GetString()));
        Assert.Equal("/m/OST/Y", releases[1].GetProperty("path").GetString());
    }

    [Fact]
    public void MixedMultiReleasePostProcessingScopesTargetPathAndPlacedFilesToPostProcessingReleases()
    {
        var singleMixed = JobState.From([
            Release(7, "Album", JobStatus.HandedOff, "/data/processing/j_7/7", placed: ["01.flac"]) with
            {
                RuleInstruction = "Tag with beets.",
                Destination = "/data/media/music/Album",
            },
            Release(8, "Movie", JobStatus.Completed, "/data/media/movies/Movie", rule: "movies", placed: ["movie.mkv"]),
        ]);

        Assert.Equal(JobStatus.HandedOff, singleMixed.Status);
        Assert.Equal("/data/processing/j_7/7", singleMixed.TargetPath);
        Assert.Equal(["01.flac"], singleMixed.PlacedFiles);
        Assert.Equal("/data/media/music/Album", singleMixed.Destination);

        var twoPostProcPlusCompleted = JobState.From([
            Release(7, "Album 1", JobStatus.HandedOff, "/data/processing/j_7/7", placed: ["01.flac"]) with
            {
                RuleInstruction = "Tag with beets.",
                Destination = "/data/media/music/Album 1",
            },
            Release(8, "Album 2", JobStatus.Processing, "/data/processing/j_7/8", placed: ["02.flac"]) with
            {
                RuleInstruction = "Tag with beets.",
                Destination = "/data/media/music/Album 2",
            },
            Release(9, "Movie", JobStatus.Completed, "/data/media/movies/Movie", rule: "movies", placed: ["movie.mkv"]),
        ]);

        Assert.Equal(JobStatus.Processing, twoPostProcPlusCompleted.Status);
        Assert.Equal("/data/processing/j_7", twoPostProcPlusCompleted.TargetPath);
        Assert.Equal(["7/01.flac", "8/02.flac"], twoPostProcPlusCompleted.PlacedFiles);
        Assert.Equal(3, twoPostProcPlusCompleted.Releases.Count);
        Assert.Equal("/data/media/movies/Movie", twoPostProcPlusCompleted.Releases[2].TargetPath);
    }
}
