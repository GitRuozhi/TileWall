using System.IO.Compression;
using System.Text;
using System.Text.Json;
using TileWall.Core.Application;
using TileWall.Core.Components;
using TileWall.Core.Configuration;
using TileWall.Core.Exchange;
using TileWall.Core.Grid;
using TileWall.Core.Import;
using TileWall.Core.Storage;
using TileWall.Core.Tests.Fixtures;
using TileWall.Core.Wall;
using Xunit;

namespace TileWall.Core.Tests.Exchange;

public sealed class WallPackageExportTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "wall-export-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aZ1sAAAAASUVORK5CYII=");
    private static readonly byte[] Shortcut = Encoding.UTF8.GetBytes("[InternetShortcut]\r\nURL=https://example.com/export\r\n");
    public WallPackageExportTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData(2, 4, 4, null)]
    [InlineData(4, 4, 6, "PersianCalendar")]
    [InlineData(4, 4, 6, "GregorianCalendar")]
    [InlineData(2, 6, 8, "HebrewCalendar")]
    public async Task ComponentsRoundTripWithoutLaunchEntries(int sourceClockHeight, int calendarWidth, int calendarHeight,
        string? secondaryCalendar)
    {
        var files = new LocalFileStore();
        var root = Path.Combine(_directory, "components");
        var store = new WallStore(files, new FakeLinkFileService(files), root);
        var initial = WallDocument.Empty(1, calendarWidth == 6 ? 12 : 8);
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(initial).Status);
        var search = new SearchMember { Id = "search", LocalBounds = new(0, 0, 8, 1) };
        var clock = new ClockMember { Id = "time", LocalBounds = new(0, 1, 4, sourceClockHeight),
            DisplayParts = ClockDisplayParts.Digital | ClockDisplayParts.Alternate };
        var calendar = new CalendarMember
        {
            Id = "calendar",
            LocalBounds = calendarWidth == 6 ? new(0, 1 + sourceClockHeight, calendarWidth, calendarHeight)
                : new(4, 1, calendarWidth, calendarHeight),
            SecondaryCalendar = secondaryCalendar,
        };
        var proposed = initial with
        {
            Generation = 1,
            Lanes = [new() { Groups = [new() { Id = "components", Members = [search, clock, calendar] }] }],
        };
        var committed = Assert.IsType<WallDocument>(store.Commit(initial, new(0, proposed, [])).CommittedDocument);
        var reader = new WallPackageReader((_, _, _) => throw new InvalidDataException(),
            (_, _, _) => Task.FromResult(false));
        var path = Path.Combine(_directory, "components.zip");
        string[] selected = [search.Id, clock.Id, calendar.Id];
        using var snapshot = store.CapturePackageSnapshot(committed, 1, selected);
        snapshot.CompleteAutomaticImages();
        var written = await new WallPackageWriter(reader).WriteAsync(snapshot, path, "1.6.5");
        Assert.True(written.Status == WallPackageWriteStatus.Saved, $"{written.Status}: {written.Diagnostic}");
        var read = await reader.ReadPreviewAsync(path);
        Assert.Equal(WallPackageReadStatus.Valid, read.Status);
        var preview = read.Preview!;
        Assert.Equal("search", preview.Content.Members[0].Kind);
        Assert.Equal(new WallPackageBounds(0, 0, 8, 1), preview.Content.Members[0].LocalBounds);
        Assert.Equal(new WallPackageBounds(0, 1, 4, sourceClockHeight), preview.Content.Members[1].LocalBounds);
        Assert.Equal(clock.DisplayParts, preview.Content.Members[1].DisplayParts);
        Assert.Contains(preview.Content.Members, member => member.Id == calendar.Id && member.Kind == "calendar" &&
            member.LocalBounds == (WallPackageBounds)calendar.LocalBounds && member.EntryKind is null &&
            member.SecondaryCalendar == secondaryCalendar);
        Assert.Single(preview.Manifest.Files);

        var sourceGroup = new ImportSourceGroup("components", "Components", 0) { MemberCount = selected.Length };
        var candidates = preview.Content.Members.Select(member => new ImportSourceCandidate(member.Id, member.Id, member.ToMember())
        {
            SourceKind = ImportPageSourceKind.WallPackage,
            Policy = ImportSourcePolicy.Attributed,
            SourceGroup = sourceGroup,
            HasLaunchTarget = false,
            HasRecordedPosition = true,
            HasRecordedSize = true,
        }).ToArray();
        var projection = ImportSourcePlanner.Project(initial, candidates);
        var plan = ImportSourcePlanner.TryPlan(initial, initial.Generation, projection, selected, new(1, 1));
        var imported = Assert.IsType<WallProposal>(plan.Proposal).Document.EnumerateAllMembers();
        Assert.Equal(new GridRect(0, 1, 4, 2), Assert.Single(imported.OfType<ClockMember>()).LocalBounds);
        Assert.Equal(search.LocalBounds, Assert.Single(imported.OfType<SearchMember>()).LocalBounds);
        var importedCalendar = Assert.Single(imported.OfType<CalendarMember>());
        Assert.Equal(calendar.LocalBounds, importedCalendar.LocalBounds);
        Assert.Equal(calendar.SecondaryCalendar, importedCalendar.SecondaryCalendar);
    }

    [Fact]
    public async Task WeatherPackagePreservesProviderAndGeometryWithoutLocationOrWeatherData()
    {
        var files = new LocalFileStore();
        var store = new WallStore(files, new FakeLinkFileService(files), Path.Combine(_directory, "weather-sender"));
        var weather = new WeatherMember
        {
            Id = "weather", Provider = WeatherProvider.UApiPro, LocalBounds = new(2, 1, 4, 4),
            LocationKey = "110000", LocationLabel = "Private location", TemperatureUnit = WeatherTemperatureUnit.Fahrenheit,
            Visual = new() { TitleMode = MemberTitleMode.Manual, Title = "Private location" },
        };
        var initial = WallDocument.Empty(1, 8) with
        {
            Lanes = [new() { Groups = [new() { Id = "weather-group", Members = [weather] }] }],
        };
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(initial).Status);
        var reader = new WallPackageReader((_, _, _) => throw new InvalidDataException(),
            (_, _, _) => Task.FromResult(false));
        var path = Path.Combine(_directory, "weather.zip");
        using var snapshot = store.CapturePackageSnapshot(initial, 0, [weather.Id]);
        var screenshotMember = Assert.IsType<WeatherMember>(Assert.Single(snapshot.Content.ToDocument().EnumerateAllMembers()));
        AssertPortableWeather(screenshotMember);

        var written = await new WallPackageWriter(reader).WriteAsync(snapshot, path, "1.6.6");
        Assert.True(written.Status == WallPackageWriteStatus.Saved, written.Diagnostic);
        using (var zip = ZipFile.OpenRead(path))
        using (var text = new StreamReader(zip.GetEntry("wall.json")!.Open()))
        {
            var json = await text.ReadToEndAsync();
            Assert.DoesNotContain("locationKey", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("locationLabel", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("temperatureUnit", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(weather.LocationKey, json);
            Assert.DoesNotContain(weather.LocationLabel, json);
            Assert.Equal(2, zip.Entries.Count);
        }
        var result = await reader.ReadPreviewAsync(path);
        Assert.Equal(WallPackageReadStatus.Valid, result.Status);
        var packaged = Assert.IsType<WeatherMember>(Assert.Single(result.Preview!.Content.Members).ToMember());
        AssertPortableWeather(packaged);

        var empty = WallDocument.Empty(1, 8);
        var source = new ImportSourceCandidate(weather.Id, weather.Id, packaged)
        {
            SourceKind = ImportPageSourceKind.WallPackage, Policy = ImportSourcePolicy.Attributed,
            SourceGroup = new("weather-group", "Weather", 0) { MemberCount = 1 },
            HasLaunchTarget = false, HasRecordedPosition = true, HasRecordedSize = true,
        };
        var projection = ImportSourcePlanner.Project(empty, [source]);
        var proposal = ImportSourcePlanner.TryPlan(empty, empty.Generation, projection, [weather.Id], new(1, 1));
        var imported = Assert.IsType<WeatherMember>(Assert.Single(proposal.Proposal!.Document.EnumerateAllMembers()));
        AssertPortableWeather(imported);

        void AssertPortableWeather(WeatherMember member)
        {
            Assert.Equal(weather.Provider, member.Provider);
            Assert.Equal(weather.LocalBounds, member.LocalBounds);
            Assert.Null(member.LocationKey);
            Assert.Null(member.LocationLabel);
            Assert.Null(member.Visual.Title);
            Assert.Equal(WeatherTemperatureUnit.Celsius, member.TemperatureUnit);
        }
    }

    [Fact]
    public async Task AnimatedSingleImageKeepsItsOriginalBytesAfterPackageRoundTripAndReopen()
    {
        var gif = Convert.FromBase64String("R0lGODlhDAAIAPIAAAAAAOYeLRTIXyBz9fq+HAAAAAAAAAAAACH/C05FVFNDQVBFMi4wAwEBAAAh+QQFRgAAACwAAAAABgAIAAAIDgADCBxIsKDBgwgTDgwIACH5BAktAAAALAQAAAAIAAgAAAgYAAEIGEhQgMCCAw8iVFiQIUGHCRFGlBgQACH5BA1aAAAALAQAAgAEAAQAAAgJAAcIHEiw4ICAACH5BAVBAAAALAkAAgACAAMAAAgGAAkIHBgQADs=");
        var files = new LocalFileStore();
        var links = new FakeLinkFileService(files);
        var sender = new WallStore(files, links, Path.Combine(_directory, "animation-sender"));
        var receiver = new WallStore(files, links, Path.Combine(_directory, "animation-receiver"));
        var initial = WallDocument.Empty(1, 8);
        Assert.Equal(WallOpenStatus.Loaded, sender.InitializeFresh(initial).Status);
        Assert.Equal(WallOpenStatus.Loaded, receiver.InitializeFresh(initial).Status);
        var asset = PreparedMediaAsset.FromVerifiedImage(gif, ".gif");
        var tile = new TileMember { Id = "animated", LocalBounds = new(0, 0, 2, 2),
            Images = new() { Kind = MemberImageSourceKind.Single, Media = asset.Reference } };
        var committed = Assert.IsType<WallDocument>(sender.Commit(initial, new(0, initial with
        {
            Generation = 1,
            Lanes = [new() { Groups = [new() { Id = "gifs", Members = [tile] }] }],
        }, [], [asset])).CommittedDocument);

        var reader = new WallPackageReader((_, _, _) => throw new InvalidDataException(),
            (bytes, extension, _) => Task.FromResult(extension == ".gif" && bytes.Span.SequenceEqual(gif)));
        var path = Path.Combine(_directory, "animated.zip");
        using var snapshot = sender.CapturePackageSnapshot(committed, 1, [tile.Id]);
        snapshot.CompleteAutomaticImages();
        var written = await new WallPackageWriter(reader).WriteAsync(snapshot, path, "1.6.5");
        Assert.True(written.Status == WallPackageWriteStatus.Saved, written.Diagnostic);
        var read = await reader.ReadPreviewAsync(path);
        Assert.Equal(WallPackageReadStatus.Valid, read.Status);
        var preview = read.Preview!;
        var proposed = preview.Content.ToDocument() with { Generation = 1 };
        var packagedMedia = Assert.IsType<ManagedMediaReference>(Assert.Single(proposed.EnumerateAllMembers()).Images.Media);
        using var session = await reader.OpenImportAsync(preview);
        var prepared = await session.PrepareResourcesAsync([packagedMedia], []);
        Assert.Equal(asset.Reference, Assert.Single(prepared.MediaAssets).Reference);
        var result = receiver.Commit(initial, new(0, proposed, [], prepared.MediaAssets));
        Assert.Equal(WallCommitStatus.Committed, result.Status);
        var reopened = Assert.IsType<WallDocument>(receiver.Open().Document);
        var original = Assert.IsType<ManagedMediaReference>(Assert.Single(reopened.EnumerateAllMembers()).Images.Media);
        Assert.Equal(asset.Reference, original);
        Assert.Equal(gif, File.ReadAllBytes(receiver.ManagedMediaPath(original)));
    }

    private (WallStore Store, WallDocument Document, string Root, WallPackageReader Reader) Seed(
        Func<ReadOnlyMemory<byte>, string, CancellationToken, Task<bool>>? verifyImage = null)
    {
        var files = new LocalFileStore();
        var root = Path.Combine(_directory, "data"); Directory.CreateDirectory(root);
        var media = PreparedMediaAsset.FromVerifiedImage(Png, ".png").Reference;
        var document = WallJson.Freeze(new WallDocument
        {
            Generation = 5, Columns = 2, Rows = 30,
            Settings = new() { ShowGrid = true, BackgroundMode = WallBackgroundMode.Custom,
                BackgroundMedia = new(new string('B', 64), ".png", 1), BackgroundImagePath = Path.Combine(_directory, "background.zip") },
            RecycleBinEnabled = true,
            InactiveMembers = [new TileMember { Id = "inactive", LocalBounds = new(0, 0, 2, 2) }],
            Lanes =
            [
                new() { Groups = [new() { Id = "omitted", Title = "Omitted", Members =
                    [new TileMember { Id = "unselected", LocalBounds = new(0, 0, 2, 2),
                        Entry = new("unselected", "Objects/unselected/entry.url", ManagedEntryKind.Url),
                        TargetInput = Path.Combine(_directory, "unselected-source.zip") }] }] },
                new() { Groups = [new() { Id = "mixed", Title = "Mixed", UserClaimed = true,
                    ImportSource = new() { BatchId = "old", GroupBucketKey = "old", OriginGroupId = "old" }, Members =
                    [
                        new TileMember { Id = "tile", LocalBounds = new(0, 0, 2, 2),
                            Entry = new("tile", "Objects/tile/entry.url", ManagedEntryKind.Url), TargetInput = "https://example.com/export",
                            Visual = new() { TitleMode = MemberTitleMode.Manual, Title = "Selected", BackgroundMode = MemberBackgroundMode.Color, BackgroundColor = "#FF123456" },
                            Images = new() { Kind = MemberImageSourceKind.Single, Media = media, Path = Path.Combine(_directory, "source.zip") },
                            Carousel = new() { CurrentImageId = "must-not-leak", CandidateIds = ["must-not-leak"], Queue = ["must-not-leak"] } },
                        new PuzzleMember { Id = "puzzle", LocalBounds = new(3, 1, 3, 4),
                            Partitions = [new(0, 0, 1, 4), new(1, 0, 2, 4)], Images = new() { Kind = MemberImageSourceKind.Single, Media = media } },
                        new ClockMember { Id = "clock", LocalBounds = new(0, 7, 4, 2), TimeFormat = "HH:mm:ss", DateFormat = "yyyy/M/d" },
                    ] }] },
            ],
        });
        var entry = Path.Combine(root, "Objects", "tile", "entry.url"); Directory.CreateDirectory(Path.GetDirectoryName(entry)!); File.WriteAllBytes(entry, Shortcut);
        var original = Path.Combine(root, "Media", media.Sha256, "original.png"); Directory.CreateDirectory(Path.GetDirectoryName(original)!); File.WriteAllBytes(original, Png);
        SnapshotTestData.Install(files, root, document);
        // Missing unselected entry/background media prove that selection capture
        // does not read resources outside its selected payload closure.
        var store = new WallStore(files, new FakeLinkFileService(files), root);
        var reader = new WallPackageReader((kind, bytes, token) => Task.FromResult(store.ObservePackageEntry(kind, bytes, token)),
            verifyImage ?? ((bytes, extension, _) => Task.FromResult(extension == ".png" && bytes.Span.SequenceEqual(Png))));
        return (store, document, root, reader);
    }

    [Theory]
    [InlineData(".zip")]
    [InlineData(".ZIP")]
    public async Task SelectedMixedContentKeepsOriginalLaneGroupGeometryAndOnlyItsFormalClosure(string extension)
    {
        var (store, document, _, reader) = Seed();
        using var snapshot = store.CapturePackageSnapshot(document, 5, ["tile", "puzzle", "clock"]);
        snapshot.CompleteAutomaticImages();
        var path = Path.Combine(_directory, "selected" + extension);
        var saved = await new WallPackageWriter(reader).WriteAsync(snapshot, path, "1.3.8");
        Assert.Equal(WallPackageWriteStatus.Saved, saved.Status);
        var read = await reader.ReadPreviewAsync(path);
        Assert.Equal(WallPackageReadStatus.Valid, read.Status);
        var content = read.Preview!.Content;
        Assert.Equal(2, content.Columns); Assert.Empty(content.Lanes[0].GroupIds);
        Assert.Equal(new[] { "mixed" }, content.Lanes[1].GroupIds);
        Assert.Equal(new[] { "tile", "puzzle", "clock" }, Assert.Single(content.Groups).MemberIds);
        Assert.Equal("Mixed", content.Groups[0].Title);
        Assert.Equal(new WallPackageBounds(3, 1, 3, 4), content.Members.Single(member => member.Id == "puzzle").LocalBounds);
        Assert.Equal(2, content.Members.Single(member => member.Id == "puzzle").Partitions!.Count);
        Assert.Equal("HH:mm:ss", content.Members.Single(member => member.Id == "clock").TimeFormat);
        Assert.Equal(document.Lanes[1].Groups[0].Members[0].Visual, content.Members[0].Visual);
        Assert.Single(read.Preview.Manifest.Files, file => file.Purpose == "media");
        Assert.Equal(3, read.Preview.Manifest.Files.Count); // wall + entry + one shared original.
        using var zip = ZipFile.OpenRead(path);
        using var contentStream = zip.GetEntry("wall.json")!.Open();
        using var text = new StreamReader(contentStream);
        var json = await text.ReadToEndAsync();
        Assert.DoesNotContain(Path.Combine(_directory, "source.zip").Replace("\\", "\\\\", StringComparison.Ordinal), json, StringComparison.Ordinal);
        Assert.DoesNotContain("must-not-leak", json);
        Assert.DoesNotContain("importSource", json);
        Assert.DoesNotContain("inactive", json);
        Assert.False(content.ToDocument().Settings.ShowGrid);
    }

    [Fact]
    public async Task PreviewIsAnIdenticalSidecarAndFailedSecondPublicationRestoresPreviousPair()
    {
        // The injected decoder accepts two recognizable test bitstreams.
        byte[] first = [0xFF, 0xD8, 0xFF, 0x01, 0xD9];
        byte[] next = [0xFF, 0xD8, 0xFF, 0x02, 0xD9];
        var (store, document, _, reader) = Seed((bytes, extension, _) =>
            Task.FromResult(extension == ".jpg" ? bytes.Span.SequenceEqual(first) || bytes.Span.SequenceEqual(next) :
                extension == ".png" && bytes.Span.SequenceEqual(Png)));
        using var snapshot = store.CapturePackageSnapshot(document, 5, ["tile"]);
        snapshot.CompleteAutomaticImages();
        var path = Path.Combine(_directory, "share.zip");
        var destination = await WallPackageWriter.InspectDestinationAsync(path, reader: reader);
        Assert.False(destination.RequiresOverwriteConfirmation);
        var writer = new WallPackageWriter(reader);
        var saved = await writer.WriteAsync(snapshot, destination.ZipPath, "1.6.2", previewJpeg: first, confirmedDestination: destination);
        Assert.Equal(WallPackageWriteStatus.Saved, saved.Status);
        var originalZip = File.ReadAllBytes(path);
        Assert.Equal(first, File.ReadAllBytes(destination.JpegPath));
        using (var zip = ZipFile.OpenRead(path))
        {
            using var embedded = zip.GetEntry("preview.jpg")!.Open();
            using var buffer = new MemoryStream();
            embedded.CopyTo(buffer);
            Assert.Equal(first, buffer.ToArray());
            using var manifestStream = zip.GetEntry("manifest.json")!.Open();
            using var manifest = JsonDocument.Parse(manifestStream);
            Assert.Equal("1.6.2", manifest.RootElement.GetProperty("appVersion").GetString());
            Assert.False(manifest.RootElement.TryGetProperty("formatVersion", out _));
            Assert.False(manifest.RootElement.TryGetProperty("wallSchemaVersion", out _));
        }
        Assert.Equal(WallPackageReadStatus.Valid, (await reader.ReadPreviewAsync(path)).Status);
        var overwrite = await WallPackageWriter.InspectDestinationAsync(path, reader: reader);
        Assert.True(overwrite.RequiresOverwriteConfirmation);
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            Assert.Equal(WallPackageWriteStatus.Cancelled, (await writer.WriteAsync(snapshot, path, "1.6.2", token: cancelled.Token,
                previewJpeg: next, confirmedDestination: overwrite)).Status);
            Assert.Equal(first, File.ReadAllBytes(destination.JpegPath));
        }
        var actions = new List<string>();
        writer = new WallPackageWriter(reader, (temporary, target, backup) =>
        {
            actions.Add(target);
            if (target == path) throw new IOException("The second target cannot be published.");
            WallPackageWriter.Publish(temporary, target, backup);
        });
        var failed = await writer.WriteAsync(snapshot, path, "1.6.2", previewJpeg: next, confirmedDestination: overwrite);
        Assert.Equal(WallPackageWriteStatus.IoFailure, failed.Status);
        Assert.Equal(new[] { destination.JpegPath, path }, actions);
        Assert.Equal(originalZip, File.ReadAllBytes(path));
        Assert.Equal(first, File.ReadAllBytes(destination.JpegPath));
        Assert.Empty(Directory.GetFiles(_directory, ".tilewall-*"));
    }

    [Fact]
    public async Task ExistingSeparateJpgWithUnknownOwnershipIsPreserved()
    {
        var (store, document, _, reader) = Seed();
        using var snapshot = store.CapturePackageSnapshot(document, 5, ["tile"]);
        snapshot.CompleteAutomaticImages();
        var path = Path.Combine(_directory, "unknown.zip");
        var jpeg = Path.ChangeExtension(path, ".jpg");
        byte[] unrelated = [1, 2, 3];
        File.WriteAllBytes(jpeg, unrelated);
        await Assert.ThrowsAsync<IOException>(() => WallPackageWriter.InspectDestinationAsync(path, reader: reader));
        var result = await new WallPackageWriter(reader).WriteAsync(snapshot, path, "1.6.2", previewJpeg: [0xFF, 0xD8, 0xFF, 0xD9]);
        Assert.Equal(WallPackageWriteStatus.IoFailure, result.Status);
        Assert.False(File.Exists(path));
        Assert.Equal(unrelated, File.ReadAllBytes(jpeg));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnObservedOriginalAlsoProtectsItsPhysicalPathThroughDirectoryLinks(bool additionalPath)
    {
        var (store, document, _, reader) = Seed();
        using var snapshot = store.CapturePackageSnapshot(document, 5, ["tile"]);
        snapshot.CompleteAutomaticImages();
        var actualDirectory = Directory.CreateDirectory(Path.Combine(_directory, "originals")).FullName;
        var linkedDirectory = Path.Combine(_directory, "linked-originals");
        try { Directory.CreateSymbolicLink(linkedDirectory, actualDirectory); }
        catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xFFFF) == 1314)
        { return; } // Windows without permission to create the fixture's symbolic link.
        var actual = Path.Combine(actualDirectory, "included.zip");
        var linked = Path.Combine(linkedDirectory, "included.zip");
        if (!additionalPath) snapshot.ProtectSourcePaths([linked]);
        File.WriteAllText(actual, "external original");
        var writer = new WallPackageWriter(reader);
        Assert.Equal(WallPackageWriteStatus.IoFailure, (await writer.WriteAsync(snapshot, actual, "1.6.2",
            additionalProtectedPaths: additionalPath ? [linked] : null)).Status);
        Assert.Equal("external original", File.ReadAllText(actual));

        File.Delete(actual);
        Directory.Delete(actualDirectory);
        var unrelated = Path.Combine(_directory, "unrelated.zip");
        Assert.Equal(WallPackageWriteStatus.Saved, (await writer.WriteAsync(snapshot, unrelated, "1.6.2",
            additionalProtectedPaths: additionalPath ? [linked] : null)).Status);
    }

    [Fact]
    public void SolidWallBackgroundProjectsANonMediaColorAndOldSettingsKeepTheRecipientColor()
    {
        var recipient = new WallSettings { BackgroundColor = "#123456" };
        var sender = new WallSettings { BackgroundMode = WallBackgroundMode.SolidColor, BackgroundColor = "#ABCDEF" };
        var restored = WallPackageSettings.Apply(WallPackageSettings.Write(sender), recipient, out var media, out _);
        Assert.Equal(WallBackgroundMode.SolidColor, restored.BackgroundMode);
        Assert.Equal(sender.BackgroundColor, restored.BackgroundColor);
        Assert.Null(media);

        var oldSettings = Encoding.UTF8.GetBytes("{\"backgroundMode\":1}");
        var imported = WallPackageSettings.Apply(oldSettings, recipient, out _, out _);
        Assert.Equal(WallBackgroundMode.Mica, imported.BackgroundMode);
        Assert.Equal(recipient.BackgroundColor, imported.BackgroundColor);

        var invalid = Encoding.UTF8.GetBytes("{\"backgroundMode\":3}");
        Assert.Throws<InvalidDataException>(() => WallPackageSettings.Apply(invalid, recipient, out _, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptionalSettingsAndCustomBackgroundAreVerifiedOnlyWhenSelected(bool corruptBackground)
    {
        var files = new LocalFileStore();
        var sender = new WallStore(files, new FakeLinkFileService(files), Path.Combine(_directory, "settings-sender"));
        var initial = WallDocument.Empty(1, 8);
        Assert.Equal(WallOpenStatus.Loaded, sender.InitializeFresh(initial).Status);
        var asset = PreparedMediaAsset.FromVerifiedImage(Png, ".png");
        var senderImagePath = Path.Combine(_directory, "sender-custom.png");
        var proposed = initial with
        {
            Generation = 1,
            Settings = new()
            {
                ShowGrid = true, WindowedColumns = 3, WindowedRows = 12, WindowedViewportWidthDip = 800,
                BackgroundMode = WallBackgroundMode.Custom, BackgroundMedia = asset.Reference, BackgroundImagePath = senderImagePath,
                BackgroundColor = "#123ABC",
            },
            Lanes = [new() { Groups = [new() { Id = "g", Members = [new ClockMember
                { Id = "clock", LocalBounds = new(0, 0, 2, 2), Images = new() { Kind = MemberImageSourceKind.None } }] }] }],
        };
        var committed = sender.Commit(initial, new(0, proposed, [], [asset])).CommittedDocument!;
        var reader = new WallPackageReader((_, _, _) => throw new InvalidDataException("No shortcut."),
            (bytes, extension, _) => Task.FromResult(extension == ".png" && bytes.Span.SequenceEqual(Png)));
        var writer = new WallPackageWriter(reader);
        var excluded = Path.Combine(_directory, "plain.zip");
        var included = Path.Combine(_directory, "settings.zip");
        using (var plain = sender.CapturePackageSnapshot(committed, 1, ["clock"]))
            Assert.Equal(WallPackageWriteStatus.Saved, (await writer.WriteAsync(plain, excluded, "1.6.2")).Status);
        using (var shared = sender.CapturePackageSnapshot(committed, 1, ["clock"], options: new(IncludeSettings: true)))
            Assert.Equal(WallPackageWriteStatus.Saved, (await writer.WriteAsync(shared, included, "1.6.2")).Status);
        var plainPreview = (await reader.ReadPreviewAsync(excluded)).Preview!;
        Assert.False(plainPreview.HasSettings);
        Assert.Single(plainPreview.Manifest.Files);
        Assert.Equal(1, sender.Open().Document!.Generation);

        var preview = (await reader.ReadPreviewAsync(included)).Preview!;
        Assert.True(preview.HasSettings);
        Assert.Equal(plainPreview.Manifest.ContentFingerprint, preview.Manifest.ContentFingerprint);
        Assert.Contains(preview.Manifest.Files, file => file.Path == "settings/settings.json");
        Assert.Contains(preview.Manifest.Files, file => file.Path == WallPackageJson.MediaPath(asset.Reference));
        var recipient = initial with { Settings = new() { WindowedColumns = 2, WindowedRows = 8, ManualWindowedViewportWidthDip = 590 } };
        using (var import = await reader.OpenImportAsync(preview))
        {
            Assert.Empty((await import.PrepareResourcesAsync([], [])).MediaAssets);
            var settings = await import.ReadSettingsAsync(recipient.Settings);
            Assert.True(settings.ShowGrid);
            Assert.Equal(recipient.Settings.WindowedColumns, settings.WindowedColumns);
            Assert.Equal(recipient.Settings.WindowedRows, settings.WindowedRows);
            Assert.Equal(recipient.Settings.ManualWindowedViewportWidthDip, settings.ManualWindowedViewportWidthDip);
            Assert.Null(settings.BackgroundImagePath);
            Assert.Equal(asset.Reference, settings.BackgroundMedia);
            Assert.Equal(proposed.Settings.BackgroundColor, settings.BackgroundColor);
            var prepared = await import.PrepareResourcesAsync([], [], includeSettings: true);
            Assert.Equal(asset.Reference, Assert.Single(prepared.MediaAssets).Reference);
            var receiver = new WallStore(files, new FakeLinkFileService(files), Path.Combine(_directory, "settings-receiver"));
            Assert.Equal(WallOpenStatus.Loaded, receiver.InitializeFresh(recipient).Status);
            var imported = receiver.Commit(recipient,
                new(0, preview.Content.ToDocument() with { Generation = 1, Settings = settings }, [], prepared.MediaAssets));
            Assert.Equal(WallCommitStatus.Committed, imported.Status);
            var reopened = receiver.Open().Document!;
            Assert.True(reopened.Settings.ShowGrid);
            Assert.Equal(Png, File.ReadAllBytes(receiver.ManagedMediaPath(reopened.Settings.BackgroundMedia!)));
            Assert.Equal("clock", Assert.Single(reopened.EnumerateAllMembers()).Id);
        }
        using (var zip = ZipFile.Open(included, ZipArchiveMode.Update))
            zip.GetEntry(corruptBackground ? WallPackageJson.MediaPath(asset.Reference) : "settings/settings.json")!.Delete();
        var damaged = await reader.ReadPreviewAsync(included);
        Assert.Equal(WallPackageReadStatus.Valid, damaged.Status);
        using var damagedImport = await reader.OpenImportAsync(damaged.Preview!);
        Assert.Empty((await damagedImport.PrepareResourcesAsync([], [])).MediaAssets);
        await Assert.ThrowsAsync<InvalidDataException>(() => damagedImport.ReadSettingsAsync(recipient.Settings));
    }

    [Fact]
    public async Task FrozenEntriesAndOriginalHandlesSurviveLaterCommittedWallChanges()
    {
        var (store, document, root, reader) = Seed();
        using var snapshot = store.CapturePackageSnapshot(document, 5, ["tile"]);
        snapshot.CompleteAutomaticImages();
        File.WriteAllBytes(Path.Combine(root, "Objects", "tile", "entry.url"), Encoding.UTF8.GetBytes("[InternetShortcut]\r\nURL=https://example.com/new\r\n"));
        SnapshotTestData.Install(new LocalFileStore(), root, document with { Generation = 6 });
        var original = store.ManagedMediaPath(document.Lanes[1].Groups[0].Members[0].Images.Media!);
        if (OperatingSystem.IsWindows()) Assert.Throws<IOException>(() => File.WriteAllBytes(original, [0]));
        var path = Path.Combine(_directory, "frozen.zip");
        Assert.Equal(WallPackageWriteStatus.Saved, (await new WallPackageWriter(reader).WriteAsync(snapshot, path, "1.3.8")).Status);
        var preview = (await reader.ReadPreviewAsync(path)).Preview!;
        using var batch = await reader.OpenImportAsync(preview);
        Assert.Equal("https://example.com/export", (await batch.ReadEntryAsync("tile")).Identity.Target.TrimEnd('/'));
        Assert.Equal(5, snapshot.Generation);
    }

    [Fact]
    public async Task AllActiveSelectionIncludesBothGroupsAndNeverSettingsOrInactiveMembers()
    {
        var (store, document, root, reader) = Seed();
        var entry = Path.Combine(root, "Objects", "unselected", "entry.url");
        Directory.CreateDirectory(Path.GetDirectoryName(entry)!); File.WriteAllBytes(entry, Shortcut);
        var ids = document.Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members).Select(member => member.Id);
        using var snapshot = store.CapturePackageSnapshot(document, 5, ids);
        snapshot.CompleteAutomaticImages();
        var path = Path.Combine(_directory, "all.zip");
        Assert.Equal(WallPackageWriteStatus.Saved, (await new WallPackageWriter(reader).WriteAsync(snapshot, path, "1.3.8")).Status);
        var preview = (await reader.ReadPreviewAsync(path)).Preview!;
        Assert.Equal(new[] { "omitted", "mixed" }, preview.Content.Groups.Select(group => group.Id));
        Assert.Equal(4, preview.Content.Members.Count);
        Assert.DoesNotContain(preview.Content.Members, member => member.Id == "inactive");
        Assert.Null(preview.Content.ToDocument().Settings.BackgroundMedia);
        Assert.DoesNotContain(preview.Manifest.Files, file => file.Sha256 == document.Settings.BackgroundMedia!.Sha256);
    }

    [Fact]
    public void SelectedOriginalReparsePathIsRejectedAtItsReadBoundary()
    {
        var (_, document, root, _) = Seed();
        var files = new InMemoryFileStore();
        SnapshotTestData.Install(files, root, document);
        files.WriteAllBytes(Path.Combine(root, "Objects", "tile", "entry.url"), Shortcut);
        var reference = document.Lanes[1].Groups[0].Members[0].Images.Media!;
        var directory = Path.Combine(root, "Media", reference.Sha256);
        files.WriteAllBytes(Path.Combine(directory, "original.png"), Png);
        files.ReparsePaths.Add(directory);
        var store = new WallStore(files, new FakeLinkFileService(files), root);
        Assert.Throws<IOException>(() => store.CapturePackageSnapshot(document, 5, ["tile"]));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("inactive")]
    [InlineData("removed")]
    [InlineData("stale")]
    [InlineData("changed-config")]
    [InlineData("missing-entry")]
    [InlineData("changed-original")]
    public void InvalidOrChangedSelectionCannotProduceASnapshot(string failure)
    {
        var (store, document, root, _) = Seed();
        string[] selected = failure == "empty" ? [] : [failure is "inactive" or "removed" ? failure : "tile"];
        if (failure == "changed-config") File.WriteAllBytes(Path.Combine(root, "state.json"), UserDataSnapshotJson.Prepare(document with { Generation = 6 }).ManifestBytes);
        if (failure == "missing-entry") File.Delete(Path.Combine(root, "Objects", "tile", "entry.url"));
        if (failure == "changed-original") File.WriteAllBytes(store.ManagedMediaPath(document.Lanes[1].Groups[0].Members[0].Images.Media!), [0]);
        if (failure is "empty" or "inactive" or "removed")
            Assert.Throws<InvalidDataException>(() => store.CapturePackageSnapshot(document, 5, selected));
        else Assert.ThrowsAny<IOException>(() => store.CapturePackageSnapshot(document, failure == "stale" ? 4 : 5, selected));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("validation")]
    [InlineData("changed-target")]
    public async Task CancellationValidationAndDestinationCompetitionPreserveExistingTarget(string failure)
    {
        var path = Path.Combine(_directory, "protected.zip"); File.WriteAllText(path, "original");
        using var cancel = new CancellationTokenSource();
        var (store, document, _, reader) = Seed((_, _, _) =>
        {
            if (failure == "cancel") cancel.Cancel();
            if (failure == "changed-target") File.WriteAllText(path, "external change");
            return Task.FromResult(failure != "validation");
        });
        using var snapshot = store.CapturePackageSnapshot(document, 5, ["tile"]);
        snapshot.CompleteAutomaticImages();
        var result = await new WallPackageWriter(reader).WriteAsync(snapshot, path, "1.3.8", token: cancel.Token);
        Assert.Equal(failure switch { "cancel" => WallPackageWriteStatus.Cancelled, "validation" => WallPackageWriteStatus.InvalidPackage, _ => WallPackageWriteStatus.IoFailure }, result.Status);
        Assert.Equal(failure == "changed-target" ? "external change" : "original", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_directory, ".tilewall-*.tmp"));
    }

    [Fact]
    public async Task ContainerBudgetRejectionDoesNotCreateOutputOrLoseExistingTarget()
    {
        var (store, document, _, reader) = Seed();
        using var snapshot = store.CapturePackageSnapshot(document, 5, ["tile"]);
        snapshot.CompleteAutomaticImages();
        var path = Path.Combine(_directory, "budget.zip"); File.WriteAllText(path, "keep");
        var result = await new WallPackageWriter(reader).WriteAsync(snapshot, path, "1.3.8", limits: new() { MaximumEntries = 2 });
        Assert.Equal(WallPackageWriteStatus.InvalidPackage, result.Status);
        Assert.Equal("keep", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_directory, ".tilewall-*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompetitionAtThePublicationPointNeverLosesTheOtherWritersFile(bool initiallyExists)
    {
        var (store, document, _, reader) = Seed();
        using var snapshot = store.CapturePackageSnapshot(document, 5, ["tile"]);
        snapshot.CompleteAutomaticImages();
        var path = Path.Combine(_directory, "last-instant.zip");
        if (initiallyExists) File.WriteAllText(path, "original");
        var writer = new WallPackageWriter(reader, WallPackageWriter.Publish, () => File.WriteAllText(path, "last instant external write"));
        var result = await writer.WriteAsync(snapshot, path, "1.4.0");
        if (initiallyExists)
        {
            Assert.Equal(WallPackageWriteStatus.DestinationChanged, result.Status);
            Assert.NotNull(result.PreservedPath);
            Assert.Equal("last instant external write", File.ReadAllText(result.PreservedPath));
            Assert.Equal(WallPackageReadStatus.Valid, (await reader.ReadPreviewAsync(path)).Status);
        }
        else
        {
            Assert.Equal(WallPackageWriteStatus.ResultUnknown, result.Status);
            Assert.Equal("last instant external write", File.ReadAllText(path));
        }
    }

    [Fact]
    public async Task DisappearingDestinationDoesNotReportAnUncreatedRecoveryFile()
    {
        var (store, document, _, reader) = Seed();
        using var snapshot = store.CapturePackageSnapshot(document, 5, ["tile"]);
        snapshot.CompleteAutomaticImages();
        var path = Path.Combine(_directory, "disappeared.zip"); File.WriteAllText(path, "original");
        var writer = new WallPackageWriter(reader, WallPackageWriter.Publish, () => File.Delete(path));
        var result = await writer.WriteAsync(snapshot, path, "1.4.0");
        Assert.Equal(WallPackageWriteStatus.ResultUnknown, result.Status);
        Assert.Null(result.PreservedPath);
        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFiles(_directory, ".tilewall-preserved-*.bak"));
    }

    [Theory]
    [InlineData("before", WallPackageWriteStatus.IoFailure)]
    [InlineData("after", WallPackageWriteStatus.Saved)]
    [InlineData("cancel-after", WallPackageWriteStatus.Saved)]
    [InlineData("unknown", WallPackageWriteStatus.ResultUnknown)]
    public async Task PublicationExceptionsAreClassifiedByReadBackWithoutDeletingDestination(string failure, WallPackageWriteStatus expected)
    {
        var (store, document, _, reader) = Seed();
        using var snapshot = store.CapturePackageSnapshot(document, 5, ["tile"]);
        snapshot.CompleteAutomaticImages();
        var path = Path.Combine(_directory, "publish.zip"); File.WriteAllText(path, "original");
        using var cancel = new CancellationTokenSource();
        var writer = new WallPackageWriter(reader, (temporary, destination, backup) =>
        {
            if (failure is "after" or "cancel-after") WallPackageWriter.Publish(temporary, destination, backup);
            if (failure == "unknown") File.WriteAllText(destination, "another writer");
            if (failure == "cancel-after") { cancel.Cancel(); throw new OperationCanceledException(cancel.Token); }
            throw new IOException("Injected publication failure");
        });
        var result = await writer.WriteAsync(snapshot, path, "1.3.8", token: cancel.Token);
        Assert.Equal(expected, result.Status);
        if (expected == WallPackageWriteStatus.Saved) Assert.Equal(WallPackageReadStatus.Valid, (await reader.ReadPreviewAsync(path)).Status);
        else Assert.Equal(failure == "unknown" ? "another writer" : "original", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_directory, ".tilewall-*.tmp"));
    }

    [Theory]
    [InlineData("data")]
    [InlineData("selected-source")]
    [InlineData("unselected-source")]
    [InlineData("background-source")]
    [InlineData("extra-source")]
    [InlineData("directory")]
    [InlineData("extension")]
    [InlineData("legacy-extension")]
    public async Task OutputCannotOverwriteKnownSourcesOrManagedData(string failure)
    {
        var (store, document, root, reader) = Seed();
        using var snapshot = store.CapturePackageSnapshot(document, 5, ["tile"]);
        snapshot.CompleteAutomaticImages();
        var path = failure switch
        {
            "data" => Path.Combine(root, "inside.zip"),
            "selected-source" => Path.Combine(_directory, "source.zip"),
            "unselected-source" => Path.Combine(_directory, "unselected-source.zip"),
            "background-source" => Path.Combine(_directory, "background.zip"),
            "extra-source" => Path.Combine(_directory, "input.zip"),
            "directory" => Path.Combine(_directory, "folder.zip"),
            "legacy-extension" => Path.Combine(_directory, "legacy.twpack"),
            _ => Path.Combine(_directory, "wrong.exe"),
        };
        if (failure == "directory") Directory.CreateDirectory(path); else File.WriteAllText(path, "keep");
        var result = await new WallPackageWriter(reader).WriteAsync(snapshot, path, "1.3.8", additionalProtectedPaths: failure == "extra-source" ? [path] : null);
        Assert.NotEqual(WallPackageWriteStatus.Saved, result.Status);
        if (failure != "directory") Assert.Equal("keep", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_directory, ".tilewall-*.tmp"));
    }

    [Fact]
    public async Task SnapshotReservationFreezesIdsAndEndsBeforeWriterRuns()
    {
        var files = new InMemoryFileStore(); var root = Path.Combine(_directory, "session");
        var session = new WallSession(root, files, new FakeLinkFileService(files));
        Assert.Equal(WallOpenStatus.Loaded, session.Open(1, 10).Status);
        var member = new ClockMember
        {
            Id = "clock",
            LocalBounds = new GridRect(0, 0, 2, 2),
            DisplayParts = ClockDisplayParts.Digital,
        };
        var current = session.Current with { Lanes = [new WallLane { Groups = [new StartGroup { Id = "g", Members = [member] }] }] };
        SnapshotTestData.Install(files, root, current);
        Assert.Equal(WallOpenStatus.Loaded, session.Open(1, 10).Status);
        var executor = new DeferredExecutor(); session.ConfigureAsyncExecution(executor, _ => Task.CompletedTask);
        var selected = new List<string> { "clock" };
        var capture = session.CapturePackageSnapshotAsync(0, selected);
        selected.Clear();
        Assert.True(session.WritePending);
        Assert.Throws<InvalidOperationException>(() => { _ = session.CapturePackageSnapshotAsync(0, ["clock"]); });
        executor.Run();
        using var snapshot = await capture;
        Assert.False(session.WritePending);
        Assert.Equal("clock", Assert.Single(snapshot.Content.Members).Id);
        Assert.Throws<IOException>(() => { _ = session.CapturePackageSnapshotAsync(1, ["clock"]); });
    }

    [Fact]
    public async Task FailedSnapshotCaptureReleasesSessionReservation()
    {
        var files = new InMemoryFileStore(); var root = Path.Combine(_directory, "cancelled-session");
        var session = new WallSession(root, files, new FakeLinkFileService(files));
        Assert.Equal(WallOpenStatus.Loaded, session.Open(1, 10).Status);
        var executor = new DeferredExecutor(); session.ConfigureAsyncExecution(executor, _ => Task.CompletedTask);
        using var cancel = new CancellationTokenSource();
        var capture = session.CapturePackageSnapshotAsync(0, ["no-member"], cancel.Token);
        Assert.True(session.WritePending); cancel.Cancel(); executor.Run();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { using var snapshot = await capture; });
        Assert.False(session.WritePending);
    }

    [Fact]
    public async Task AppearanceVariantsAndResponsiveModeRoundTripThroughWallPackage()
    {
        var files = new LocalFileStore();
        var root = Path.Combine(_directory, "responsive-package");
        var store = new WallStore(files, new FakeLinkFileService(files), root);
        var initial = WallDocument.Empty(1, 8);
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(initial).Status);

        var darkAsset = PreparedMediaAsset.FromVerifiedImage(Png, ".png");
        var lightBytes = Png.Concat(new byte[] { 0x00, 0x01, 0x02 }).ToArray();
        var lightAsset = PreparedMediaAsset.FromVerifiedImage(lightBytes, ".png");
        var tile = new TileMember
        {
            Id = "dual-single",
            LocalBounds = new(0, 0, 2, 2),
            Visual = new MemberVisual { BackgroundMode = MemberBackgroundMode.Color, BackgroundColor = "#112233" },
            Images = new MemberImageSource
            {
                Kind = MemberImageSourceKind.Single,
                Path = @"C:\icons\dark.png",
                Media = darkAsset.Reference,
                AutoAppearance = false,
                ResponsiveMode = ResponsiveAppearanceMode.LightAndDark,
                IconSource = IconSourcePreference.None,
            }.WithVariant(AppearanceVariantKeys.Light, new AppearanceVariant
            {
                BackgroundColor = "#DDEEFF",
                Path = @"C:\icons\light.png",
                Media = lightAsset.Reference,
            }),
        };
        var proposed = initial with
        {
            Generation = 1,
            Lanes = [new() { Groups = [new() { Id = "g1", Members = [tile] }] }],
        };
        var committed = Assert.IsType<WallDocument>(store.Commit(initial, new(0, proposed, [], [darkAsset, lightAsset])).CommittedDocument);
        var reader = new WallPackageReader((_, _, _) => throw new InvalidDataException(),
            (_, _, _) => Task.FromResult(true));
        var path = Path.Combine(_directory, "responsive.zip");
        using var snapshot = store.CapturePackageSnapshot(committed, 1, [tile.Id]);
        snapshot.CompleteAutomaticImages();
        var written = await new WallPackageWriter(reader).WriteAsync(snapshot, path, "1.7.4");
        Assert.True(written.Status == WallPackageWriteStatus.Saved, $"{written.Status}: {written.Diagnostic}");

        var read = await reader.ReadPreviewAsync(path);
        Assert.Equal(WallPackageReadStatus.Valid, read.Status);
        var exported = Assert.Single(read.Preview!.Content.Members);
        Assert.Equal(darkAsset.Reference, exported.Images.Media);
        Assert.Equal(ResponsiveAppearanceMode.LightAndDark, exported.Images.ResponsiveMode);
        Assert.NotNull(exported.Images.AppearanceVariants);
        Assert.Equal(lightAsset.Reference, exported.Images.AppearanceVariants![AppearanceVariantKeys.Light].Media);
        Assert.Equal("#DDEEFF", exported.Images.AppearanceVariants[AppearanceVariantKeys.Light].BackgroundColor);
        Assert.Contains(read.Preview.Manifest.Files, f => f.Sha256 == lightAsset.Reference.Sha256);

        var importedMember = exported.ToMember();
        Assert.Equal(ResponsiveAppearanceMode.LightAndDark, importedMember.Images.ResponsiveMode);
        Assert.Equal(lightAsset.Reference, importedMember.Images.GetVariant(AppearanceVariantKeys.Light)?.Media);
        Assert.Equal("#DDEEFF", importedMember.Images.GetVariant(AppearanceVariantKeys.Light)?.BackgroundColor);
        Assert.Null(importedMember.Images.GetVariant(AppearanceVariantKeys.Light)?.Path);
    }

    [Fact]
    public async Task ExportWithoutLinksStripsTargetsAndConvertsAutomaticIconsToStaticImageTiles()
    {
        var files = new LocalFileStore();
        var root = Path.Combine(_directory, "strip-links-export");
        var links = new FakeLinkFileService(files);
        var store = new WallStore(files, links, root);
        var initial = WallDocument.Empty(1, 8);
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(initial).Status);

        var customImage = PreparedMediaAsset.FromVerifiedImage(Png, ".png");
        var darkIcon = PreparedMediaAsset.FromVerifiedImage(Png, ".png");
        var lightIconBytes = Png.Concat(new byte[] { 0x09, 0x08, 0x07 }).ToArray();
        var lightIcon = PreparedMediaAsset.FromVerifiedImage(lightIconBytes, ".png");

        var autoTile = new TileMember
        {
            Id = "auto-tile",
            LocalBounds = new(0, 0, 2, 2),
            Visual = new MemberVisual { Title = "My Editor" },
            Entry = new ManagedEntryReference("auto-tile", "Objects/auto-tile/entry.lnk", ManagedEntryKind.Lnk),
            TargetInput = @"C:\Secret\MyApp\editor.exe",
            SourceShortcutPath = @"C:\Users\Secret\Desktop\editor.lnk",
            TargetDisplayName = "Secret Editor",
            NotificationsMuted = true,
            Images = new MemberImageSource { Kind = MemberImageSourceKind.Automatic },
        };
        var puzzleTile = new PuzzleMember
        {
            Id = "custom-puzzle",
            LocalBounds = new(2, 0, 2, 2),
            Partitions = [new(0, 0, 1, 2), new(1, 0, 1, 2)],
            Visual = new MemberVisual { Title = "Art Wall" },
            Entry = new ManagedEntryReference("custom-puzzle", "Objects/custom-puzzle/entry.url", ManagedEntryKind.Url),
            TargetInput = "https://private.example.invalid/board",
            Images = new MemberImageSource
            {
                Kind = MemberImageSourceKind.Single,
                Path = @"D:\Private\art.png",
                Media = customImage.Reference,
            },
        };
        var folderTile = new TileMember
        {
            Id = "folder-tile",
            LocalBounds = new(0, 2, 2, 2),
            TargetInput = @"C:\Secret\Notes",
            Images = new MemberImageSource
            {
                Kind = MemberImageSourceKind.Folder,
                Path = @"D:\Private\Photos",
            },
        };
        var clock = new ClockMember { Id = "clock", LocalBounds = new(2, 2, 2, 2) };
        var proposed = initial with
        {
            Generation = 1,
            Lanes = [new() { Groups = [new() { Id = "g1", Title = "Showcase", Members = [autoTile, puzzleTile, folderTile, clock] }] }],
        };
        var entryChanges = new EntryChange[]
        {
            new EntryChange.CreateLink("auto-tile", @"C:\Secret\MyApp\editor.exe"),
            new EntryChange.CreateUrl("custom-puzzle", "https://private.example.invalid/board"),
        };
        var committed = Assert.IsType<WallDocument>(store.Commit(initial, new(0, proposed, entryChanges, [customImage])).CommittedDocument);

        var reader = new WallPackageReader((_, _, _) => throw new InvalidDataException("No entries should be observed when links are stripped."),
            (_, _, _) => Task.FromResult(true));
        var zipPath = Path.Combine(_directory, "public-share.zip");
        using var snapshot = store.CapturePackageSnapshot(committed, 1, ["auto-tile", "custom-puzzle", "folder-tile", "clock"],
            options: new WallPackageExportOptions(IncludeSettings: false, IncludeGalleries: false, IncludeLinks: false));
        Assert.NotNull(snapshot.EntrySha256("auto-tile"));
        Assert.Equal(2, snapshot.AutomaticImageMembers.Count);
        var preparedSeries = new PreparedAutomaticIconSeries(
            new AutomaticIconSeries(
                @"exe:C:\Secret\MyApp\editor.exe",
                [new AutomaticIconFrame(darkIcon.Reference, 1, 1)],
                0,
                2,
                2)
            {
                LightSelectedFrame = 0,
                LightFrames = [new AutomaticIconFrame(lightIcon.Reference, 1, 1)],
            },
            [darkIcon, lightIcon]);
        snapshot.CompleteAutomaticImages(new Dictionary<string, PreparedAutomaticIconSeries?>(StringComparer.Ordinal)
        {
            ["auto-tile"] = preparedSeries,
            ["clock"] = null,
        });
        snapshot.FinalizeStrippedLinks();

        var written = await new WallPackageWriter(reader).WriteAsync(snapshot, zipPath, "1.7.6");
        Assert.True(written.Status == WallPackageWriteStatus.Saved, $"{written.Status}: {written.Diagnostic}");

        using (var archive = ZipFile.OpenRead(zipPath))
        {
            Assert.DoesNotContain(archive.Entries, entry => entry.FullName.StartsWith("objects/", StringComparison.OrdinalIgnoreCase));
            using var wallReader = new StreamReader(archive.GetEntry("wall.json")!.Open());
            var wallJson = await wallReader.ReadToEndAsync();
            Assert.DoesNotContain("Secret", wallJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("private.example.invalid", wallJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Photos", wallJson, StringComparison.OrdinalIgnoreCase);
        }

        var preview = await reader.ReadPreviewAsync(zipPath);
        Assert.Equal(WallPackageReadStatus.Valid, preview.Status);
        var exportedAuto = Assert.Single(preview.Preview!.Content.Members, m => m.Id == "auto-tile");
        Assert.Null(exportedAuto.EntryKind);
        Assert.Null(exportedAuto.TargetInput);
        Assert.Null(exportedAuto.SourceShortcutPath);
        Assert.Null(exportedAuto.TargetDisplayName);
        Assert.Equal("My Editor", exportedAuto.Visual.Title);
        Assert.Equal(MemberImageSourceKind.Single, exportedAuto.Images.Kind);
        Assert.Equal(darkIcon.Reference, exportedAuto.Images.Media);
        Assert.Null(exportedAuto.Images.IconSeries);
        Assert.Equal(ResponsiveAppearanceMode.LightAndDark, exportedAuto.Images.ResponsiveMode);
        Assert.Equal(lightIcon.Reference, exportedAuto.Images.AppearanceVariants![AppearanceVariantKeys.Light].Media);

        var exportedPuzzle = Assert.Single(preview.Preview.Content.Members, m => m.Id == "custom-puzzle");
        Assert.Null(exportedPuzzle.EntryKind);
        Assert.Null(exportedPuzzle.TargetInput);
        Assert.Equal("Art Wall", exportedPuzzle.Visual.Title);
        Assert.Equal(MemberImageSourceKind.Single, exportedPuzzle.Images.Kind);
        Assert.Equal(customImage.Reference, exportedPuzzle.Images.Media);

        var exportedFolder = Assert.Single(preview.Preview.Content.Members, m => m.Id == "folder-tile");
        Assert.Null(exportedFolder.TargetInput);
        Assert.Equal(MemberImageSourceKind.None, exportedFolder.Images.Kind);
        Assert.Null(exportedFolder.Images.Path);

        Assert.Contains(preview.Preview.Content.Members, m => m.Id == "clock" && m.Kind == "clock");

        var restoredAuto = exportedAuto.ToMember();
        Assert.Null(restoredAuto.Entry);
        Assert.Null(restoredAuto.TargetInput);
        Assert.Equal(MemberImageSourceKind.Single, restoredAuto.Images.Kind);
        Assert.Equal(darkIcon.Reference, restoredAuto.Images.Media);
    }

    private sealed class DeferredExecutor : IWallStorageExecutor
    {
        private Action? _work;
        public Task<T> ExecuteAsync<T>(Func<T> work)
        {
            var completed = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _work = () => { try { completed.SetResult(work()); } catch (Exception ex) { completed.SetException(ex); } };
            return completed.Task;
        }
        internal void Run() => (_work ?? throw new InvalidOperationException())();
        public Task ShutdownAsync() => Task.CompletedTask;
    }
}
