using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.ForcedSubtitles.Configuration;
using Jellyfin.Plugin.ForcedSubtitles.Notifications;
using Jellyfin.Plugin.ForcedSubtitles.OpenSubtitles;
using Jellyfin.Plugin.ForcedSubtitles.Scanning;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.ForcedSubtitles.Tests;

/// <summary>Whole runs on real files, with stand-ins for Jellyfin and OpenSubtitles.</summary>
public sealed class ReplacementTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("forcedsubs").FullName;
    private readonly Movie _movie;
    private readonly string _subtitle;
    private readonly double[] _track;
    private readonly FakeApi _api = new();
    private readonly ScanStore _store;
    private readonly ForcedSubtitleProcessor _processor;
    private readonly ActivityLog _activity = new(NullLogger<ActivityLog>.Instance);

    public ReplacementTests()
    {
        var random = new Random(5);
        var t = 30.0;
        _track = Enumerable.Range(0, 1000).Select(_ => t += 1.2 + (random.NextDouble() * 3) + (random.Next(12) == 0 ? 25 : 0)).ToArray();

        var media = Directory.CreateDirectory(Path.Combine(_root, "media")).FullName;
        _movie = new Movie { Id = Guid.NewGuid(), Name = "Film", Path = Path.Combine(media, "Film (2001) Bluray-1080p.mkv"), ProductionYear = 2001, RunTimeTicks = TimeSpan.FromSeconds(_track[^1] + 60).Ticks };
        _movie.ProviderIds["Imdb"] = "tt0000001";
        File.WriteAllBytes(_movie.Path, new byte[70000]);
        _subtitle = Path.Combine(media, "Film (2001) Bluray-1080p.eng.forced.srt");

        var paths = Fake<IApplicationPaths>(m => m.ReturnType == typeof(string) ? _root : null);
        var config = new PluginConfiguration { ApiKey = "key", Username = "user", Password = "pass" };
        _ = new Plugin(paths, Fake<IXmlSerializer>(_ => config));

        var library = Fake<ILibraryManager>(m => m.Name == "GetItemList" ? new List<BaseItem> { _movie }
            : m.Name == "GetItemIdsWithAlternateVersions" ? Activator.CreateInstance(typeof(HashSet<Guid>)) : null);
        BaseItem.LibraryManager = library;
        var sources = Fake<IMediaSourceManager>(m => m.Name == "GetMediaStreams" ? Streams() : null);
        var encoder = Fake<ISubtitleEncoder>(m => m.Name == "GetSubtitles" ? Task.FromResult<Stream>(new MemoryStream(Srt(_track))) : null);
        var inspector = new SubtitleInspector(Fake<ILocalizationManager>(_ => null), sources, library);
        _store = new ScanStore(paths, NullLogger<ScanStore>.Instance);
        _processor = new ForcedSubtitleProcessor(
            library,
            new SubtitleSaver(library, Fake<ILibraryMonitor>(_ => null), _activity, paths),
            Fake<IProviderManager>(_ => null),
            Fake<IFileSystem>(_ => null),
            new OpenSubtitlesClient(_api, new CredentialsProvider(paths, NullLogger<CredentialsProvider>.Instance), paths, NullLogger<OpenSubtitlesClient>.Instance),
            inspector,
            _store,
            new TimingChecker(encoder, inspector, _activity),
            _activity,
            new SubtitleNotifier(null!, _activity));
    }

    // Lines from the first half in place, the second half 45 s late.
    private byte[] WrongCut => Srt(_track.Where((_, i) => i % 5 == 0).Select((t, i) => i < 100 ? t : t + 45));

    private byte[] Good(int step) => Srt(_track.Where((_, i) => i % step == 0));

    private string Backups => Path.Combine(_root, "ForcedSubtitles", "backup");

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task WrongSubtitle_StaysUntilAReplacementIsFound()
    {
        var old = WrongCut;
        File.WriteAllBytes(_subtitle, old);

        // The first run records what the video has; the second checks its timing.
        await Daily();
        await Daily();
        Assert.Equal(old, File.ReadAllBytes(_subtitle));
        Assert.True(_store.Get(_movie.Id)!.NeedsReplacement);
        Assert.NotNull(_store.Get(_movie.Id)!.Warning);

        // One that is just as bad doesn't replace it either.
        var record = _store.Get(_movie.Id)!;
        record.ReplacementChecked = null;
        _api.Add(1, "Film.2001.1080p.BluRay-AAA", Srt(_track.Where((_, i) => i % 4 == 0).Select((t, i) => i < 100 ? t : t + 70)));
        await Daily();
        Assert.Equal(old, File.ReadAllBytes(_subtitle));
        Assert.Equal([1], _api.Downloaded);
        Assert.Equal([1], record.RejectedFileIds);

        // Not searched again until the wait is over.
        _api.Add(2, "Film.2001.1080p.BluRay-BBB", Good(3));
        await Daily();
        Assert.Equal([1], _api.Downloaded);

        record.ReplacementChecked = null;
        await Daily();
        Assert.Equal([1, 2], _api.Downloaded);
        record = _store.Get(_movie.Id)!;
        Assert.Equal(ScanStatus.Downloaded, record.Status);
        Assert.False(record.NeedsReplacement);
        Assert.Null(record.Warning);
        Assert.Equal(Good(3), File.ReadAllBytes(record.SavedPath!));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(_subtitle)!, "*.srt"));
        Assert.Equal(old, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Backups, "*", SearchOption.AllDirectories))));
    }

    [Fact]
    public async Task FindBetter_KeepsAGoodSubtitle_UnlessThereIsAnExactMatch()
    {
        File.WriteAllBytes(_subtitle, Good(5));
        await Daily();
        _api.Add(1, "Film.2001.1080p.BluRay-AAA", Good(4));
        await FindBetter();
        Assert.Empty(_api.Downloaded);
        Assert.Equal(Good(5), File.ReadAllBytes(_subtitle));

        _api.Add(2, "Film.2001.1080p.BluRay-BBB", Good(3), true);
        await FindBetter();
        Assert.Equal([2], _api.Downloaded);
        Assert.Equal(Good(3), File.ReadAllBytes(_store.Get(_movie.Id)!.SavedPath!));
        Assert.Single(Directory.GetFiles(Backups, "*", SearchOption.AllDirectories));

        // Nothing beats an exact match.
        await FindBetter();
        Assert.Equal([2], _api.Downloaded);
    }

    [Fact]
    public async Task FindBetter_WhenTimingIsUnclear_OnlyTakesOneThatChecksOut()
    {
        // Too few lines to judge, like many forced subtitles.
        var old = Srt([100, 900, 1500]);
        File.WriteAllBytes(_subtitle, old);
        await Daily();
        _api.Add(1, "Film.2001.1080p.BluRay-AAA", Srt([101, 905, 1400]));
        await FindBetter();
        Assert.Equal([1], _api.Downloaded);
        Assert.Equal(old, File.ReadAllBytes(_subtitle));

        // Not downloaded again, and not ruled out either.
        await FindBetter();
        Assert.Equal([1], _api.Downloaded);
        Assert.Empty(_store.Get(_movie.Id)!.RejectedFileIds);

        _api.Add(2, "Film.2001.1080p.BluRay-BBB", Good(3));
        await FindBetter();
        Assert.Equal([1, 2], _api.Downloaded);
        Assert.Equal(Good(3), File.ReadAllBytes(_store.Get(_movie.Id)!.SavedPath!));
    }

    private static byte[] Srt(IEnumerable<double> starts)
    {
        static string T(double s) => TimeSpan.FromSeconds(s).ToString(@"hh\:mm\:ss\,fff");
        return Encoding.UTF8.GetBytes(string.Concat(starts.Select((s, i) => $"{i + 1}\r\n{T(s)} --> {T(s + 1)}\r\nLine\r\n\r\n")));
    }

    private static T Fake<T>(Func<MethodInfo, object?> answer)
        where T : class
    {
        var fake = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)fake).Answer = answer;
        return fake;
    }

    private Task Daily() => Run(false);

    private Task FindBetter() => Run(true);

    private async Task Run(bool better)
    {
        await _processor.RunCoreAsync(false, better ? [_movie] : null, better ? "Film" : null, better, new Progress<double>(), CancellationToken.None);
        Assert.DoesNotContain(_activity.Recent(), e => e.Level.ToString() == "Error");
    }

    private List<MediaStream> Streams()
    {
        List<MediaStream> streams =
        [
            new() { Index = 0, Type = MediaStreamType.Audio, Language = "eng", Codec = "ac3" },
            new() { Index = 1, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip" },
        ];
        streams.AddRange(Directory.GetFiles(Path.GetDirectoryName(_subtitle)!, "*.srt").Select(f =>
            new MediaStream { Index = 2, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, IsForced = true, Path = f }));
        return streams;
    }

    public class FakeProxy : DispatchProxy
    {
        public Func<MethodInfo, object?> Answer { get; set; } = _ => null;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => Answer(method!) ?? (method!.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null);
    }

    private sealed class FakeApi : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Dictionary<int, (object Entry, byte[] Content)> _subtitles = [];

        public List<int> Downloaded { get; } = [];

        public void Add(int id, string release, byte[] content, bool exact = false)
            => _subtitles[id] = (new { attributes = new { language = "eng", foreign_parts_only = true, moviehash_match = exact, release, files = new[] { new { file_id = id } } } }, content);

        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/file/", StringComparison.Ordinal))
            {
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(_subtitles[int.Parse(path[6..])].Content) };
            }

            object answer;
            if (path.EndsWith("/login", StringComparison.Ordinal))
            {
                answer = new { token = "t" };
            }
            else if (path.EndsWith("/download", StringComparison.Ordinal))
            {
                var id = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.GetProperty("file_id").GetInt32();
                Downloaded.Add(id);
                answer = new { link = "https://files.test/file/" + id, remaining = 10 };
            }
            else
            {
                answer = new { data = _subtitles.Values.Select(s => s.Entry) };
            }

            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") };
        }
    }
}
