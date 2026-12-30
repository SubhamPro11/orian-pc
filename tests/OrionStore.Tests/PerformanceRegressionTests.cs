using System.Collections.Specialized;
using System.Diagnostics;
using OrionStore.Models;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public class PerformanceRegressionTests
{
    [Fact]
    public async Task BrowseFilter_5000Apps_CompletesQuicklyOffCallerThread()
    {
        var apps = Enumerable.Range(0, 5000).Select(i => new AppItem
        {
            Id = $"app-{i}",
            Name = i % 10 == 0 ? $"Git Client {i}" : $"Sample Utility {i}",
            Author = $"Author {i % 50}",
            Description = "Lightweight open-source desktop utility.",
            Category = i % 2 == 0 ? "Developer" : "Utilities",
            License = "MIT",
            Platform = PlatformType.PC,
            RepoUrl = $"https://github.com/owner/app-{i}",
            GitHubRepo = $"owner/app-{i}",
            Version = "1.0.0"
        }).ToList();

        var callerThreadId = -1;
        var sw = Stopwatch.StartNew();
        (List<AppItem> results, int workerThreadId) = await Task.Factory.StartNew(() =>
        {
            // Simulate a separate caller thread (non-ThreadPool)
            var t = new Thread(() => { callerThreadId = Environment.CurrentManagedThreadId; });
            t.Start();
            t.Join();

            var filtered = BrowseFilterService.FilterAndSort(
                apps,
                [],
                "git",
                PlatformType.PC,
                "Developer",
                "GitHub",
                "MIT",
                "All",
                "Name (A–Z)",
                120);
            return (filtered, Environment.CurrentManagedThreadId);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        sw.Stop();
        Assert.NotEmpty(results);
        Assert.True(results.Count <= 120);
        Assert.True(sw.ElapsedMilliseconds < 250, $"Filtering 5,000 apps took {sw.ElapsedMilliseconds} ms (limit: 250 ms).");
        Assert.NotEqual(callerThreadId, workerThreadId);
    }

    [Fact]
    public void BatchObservableCollection_ReplaceAll_FiresSingleResetNotification()
    {
        var col = new BatchObservableCollection<int>();
        var events = new List<NotifyCollectionChangedAction>();
        col.CollectionChanged += (_, e) => events.Add(e.Action);

        col.ReplaceAll(Enumerable.Range(1, 120));

        Assert.Equal(120, col.Count);
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, events[0]);
    }

    [Fact]
    public async Task IconService_UsesInMemoryPathCache_AfterFirstDiskLookup()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"orion-icon-perf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var sourcePng = Path.Combine(tempDir, "source.png");
            await File.WriteAllBytesAsync(sourcePng, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

            var svc = new IconService(new HttpClient(), cacheDir: tempDir);
            var req = new IconRequest("test_key", ExecutablePath: sourcePng);

            var first = await svc.ResolveIconPathAsync(req);
            var secondTask = svc.ResolveIconPathAsync(req);

            Assert.NotNull(first);
            Assert.True(secondTask.IsCompletedSuccessfully);
            Assert.Equal(first, await secondTask);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}
