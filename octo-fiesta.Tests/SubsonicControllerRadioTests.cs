using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using octo_fiesta.Controllers;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Deezer;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

public class SubsonicControllerRadioTests
{
    [Fact]
    public async Task LibrarySongMixInterleavesExternalTracksWithoutRepeatingSeedOrMatches()
    {
        var metadata = new Mock<IMusicMetadataService>(MockBehavior.Strict);
        metadata.Setup(service => service.SearchArtistsAsync("Daft Punk", 5))
            .ReturnsAsync([new Artist { Name = "Daft Punk", ExternalId = "27" }]);
        metadata.Setup(service => service.GetRadioAsync("artist", "27", 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                Pick("11", "Seed", "Daft Punk"),
                Pick("12", "Local Match", "Cassius"),
                Pick("13", "External Pick", "Cassius")
            ]);

        var controller = CreateController("library-seed", "/rest/getSimilarSongs2", enableRadio: true,
            metadata.Object, new Mock<ILocalLibraryService>().Object, path => path switch
            {
                "/rest/getSong" => """
                    {"subsonic-response":{"status":"ok","song":{"id":"library-seed","title":"Seed","artist":"Daft Punk"}}}
                    """,
                "/rest/getSimilarSongs2" => """
                    {"subsonic-response":{"status":"ok","similarSongs2":{"song":[
                        {"id":"library-seed","title":"Seed","artist":"Daft Punk"},
                        {"id":"local-match","title":"Local Match","artist":"Cassius"}]}}}
                    """,
                _ => throw new InvalidOperationException(path)
            });

        Assert.Equal(["ext-deezer-song-13", "local-match"], TrackIds(await controller.GetSimilarSongs2(), "similarSongs2"));
    }

    [Fact]
    public async Task ExternalSongCanSeedAnotherMixThroughTheSameDeezerProvider()
    {
        const string seed = "ext-deezer-song-11";
        var local = new Mock<ILocalLibraryService>();
        local.Setup(service => service.ParseExternalId(seed)).Returns((true, "deezer", "song", "11"));

        var settings = Options.Create(new SubsonicSettings());
        var metadata = new DeezerMetadataService(MockClient((path, query) => (path, query) switch
        {
            ("/track/11", "") => """{"artist":{"id":27}}""",
            ("/artist/27/radio", "?limit=3") => """
                {"data":[
                    {"id":11,"title":"Seed","artist":{"id":27,"name":"Daft Punk"}},
                    {"id":12,"title":"Unavailable","readable":false,"artist":{"id":12,"name":"Cassius"}},
                    {"id":13,"title":"New Song","readable":true,"artist":{"id":12,"name":"Cassius"}}]}
                """,
            _ => throw new InvalidOperationException(path)
        }), settings);

        var controller = CreateController(seed, "/rest/getSimilarSongs.view", enableRadio: true, metadata,
            local.Object, path => throw new InvalidOperationException(path));

        Assert.Equal(["ext-deezer-song-13"], TrackIds(await controller.GetSimilarSongs(), "similarSongs"));
    }

    [Fact]
    public async Task DisabledRadioPassesThroughTheExistingNavidromeResponse()
    {
        const string upstream = """{"subsonic-response":{"status":"ok","similarSongs2":{"song":[]}}}""";
        var metadata = new Mock<IMusicMetadataService>(MockBehavior.Strict);
        var controller = CreateController("library-seed", "/rest/getSimilarSongs2", enableRadio: false,
            metadata.Object, new Mock<ILocalLibraryService>().Object, _ => upstream);

        var result = Assert.IsType<FileContentResult>(await controller.GetSimilarSongs2());
        Assert.Equal(upstream, Encoding.UTF8.GetString(result.FileContents));
    }

    [Fact]
    public async Task LibraryArtistUsesArtistRadioAndKeepsTheRequestedCount()
    {
        var metadata = new Mock<IMusicMetadataService>(MockBehavior.Strict);
        metadata.Setup(service => service.SearchArtistsAsync("Daft Punk", 5))
            .ReturnsAsync([new Artist { Name = "Another Artist", ExternalId = "99" },
                new Artist { Name = "Daft Punk", ExternalId = "27" }]);
        metadata.Setup(service => service.GetRadioAsync("artist", "27", 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Pick("13", "New Song", "Cassius"), Pick("14", "Another Song", "Phoenix")]);

        var controller = CreateController("library-artist", "/rest/getSimilarSongs2", enableRadio: true,
            metadata.Object, new Mock<ILocalLibraryService>().Object, path => path switch
            {
                "/rest/getSong" => """{"subsonic-response":{"status":"failed","error":{"code":70}}}""",
                "/rest/getArtist" => """{"subsonic-response":{"status":"ok","artist":{"name":"Daft Punk"}}}""",
                "/rest/getSimilarSongs2" => """{"subsonic-response":{"status":"ok","similarSongs2":{"song":[]}}}""",
                _ => throw new InvalidOperationException(path)
            }, count: 1);

        Assert.Equal(["ext-deezer-song-13"], TrackIds(await controller.GetSimilarSongs2(), "similarSongs2"));
    }

    private static SubsonicController CreateController(
        string seed, string path, bool enableRadio, IMusicMetadataService metadata, ILocalLibraryService local,
        Func<string, string> upstream, int count = 3)
    {
        var settings = Options.Create(new SubsonicSettings { Url = "http://navidrome.test", EnableDeezerRadio = enableRadio });
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString($"?id={seed}&count={count}&f=json");
        var builder = new SubsonicResponseBuilder();
        return new SubsonicController(settings, metadata, local, Mock.Of<IDownloadService>(),
            new SubsonicRequestParser(), builder,
            new SubsonicModelMapper(builder, NullLogger<SubsonicModelMapper>.Instance),
            new SubsonicProxyService(MockClient((url, _) => upstream(url)), settings,
                new HttpContextAccessor { HttpContext = context }),
            Mock.Of<IHostApplicationLifetime>(), NullLogger<SubsonicController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }

    private static IHttpClientFactory MockClient(Func<string, string, string> respond)
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(request.RequestUri!.AbsolutePath, request.RequestUri.Query),
                    Encoding.UTF8, "application/json")
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(client => client.CreateClient(It.IsAny<string>())).Returns(new HttpClient(handler.Object));
        return factory.Object;
    }

    private static Song Pick(string id, string title, string artist) =>
        new() { ExternalProvider = "deezer", ExternalId = id, Title = title, Artist = artist };

    private static string[] TrackIds(IActionResult result, string element)
    {
        var output = Assert.IsType<JsonResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(output.Value));
        return document.RootElement.GetProperty("subsonic-response").GetProperty(element).GetProperty("song")
            .EnumerateArray().Select(track => track.GetProperty("id").GetString()!).ToArray();
    }
}
