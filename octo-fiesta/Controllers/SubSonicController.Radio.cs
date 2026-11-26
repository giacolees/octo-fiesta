using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Controllers;

public partial class SubsonicController
{
    [HttpGet, HttpPost]
    [Route("rest/getSimilarSongs")]
    [Route("rest/getSimilarSongs.view")]
    public Task<IActionResult> GetSimilarSongs() => GetRadioAsync("getSimilarSongs", "similarSongs");

    [HttpGet, HttpPost]
    [Route("rest/getSimilarSongs2")]
    [Route("rest/getSimilarSongs2.view")]
    public Task<IActionResult> GetSimilarSongs2() => GetRadioAsync("getSimilarSongs2", "similarSongs2");

    private async Task<IActionResult> GetRadioAsync(string endpoint, string resultName)
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        var format = parameters.GetValueOrDefault("f", "xml");
        var upstreamPath = Request.Path.Value?.EndsWith(".view", StringComparison.OrdinalIgnoreCase) == true
            ? $"rest/{endpoint}.view"
            : $"rest/{endpoint}";

        if (!_subsonicSettings.EnableDeezerRadio || _subsonicSettings.MusicService != MusicService.Deezer
            || format != "json" || string.IsNullOrWhiteSpace(id))
        {
            return await GenericEndpoint(upstreamPath);
        }

        var count = int.TryParse(parameters.GetValueOrDefault("count"), out var requested)
            ? Math.Clamp(requested, 0, 50)
            : 50;
        if (count == 0)
            return await GenericEndpoint(upstreamPath);

        var (isExternal, provider, type, remoteId) = _localLibraryService.ParseExternalId(id);
        if (isExternal && (provider != "deezer" || type is not ("song" or "artist") || remoteId == null))
            return await GenericEndpoint(upstreamPath);

        var localRequest = isExternal ? null : _proxyService.RelaySafeAsync(upstreamPath, parameters);
        var (deezerSongs, seed) = await GetDeezerRadioAsync(
            isExternal ? type : null, remoteId, parameters, count);
        var localResult = localRequest == null ? default : await localRequest;
        using var localTracks = ParseRadioResponse(localResult.Body);
        var localResponse = localTracks?.RootElement.GetProperty("subsonic-response");

        // Preserve upstream errors other than a missing local seed.
        if (localResponse is { } response
            && response.TryGetProperty("error", out var error)
            && (!error.TryGetProperty("code", out var code) || !code.TryGetInt32(out var value) || value != 70))
        {
            return File(localResult.Body!, localResult.ContentType ?? "application/json");
        }

        if (deezerSongs.Count == 0)
        {
            return localResult.Body != null
                ? File(localResult.Body, localResult.ContentType ?? "application/json")
                : _responseBuilder.CreateError(format, 70, "No radio available for this seed");
        }

        var seen = new HashSet<(string Artist, string Title)>();
        if (seed is { } seedTrack)
            seen.Add(RadioSongKey(seedTrack.Artist, seedTrack.Title));

        var library = new List<object>();
        if (localResponse is { } local && local.TryGetProperty(resultName, out var similar)
            && similar.TryGetProperty("song", out var songs) && songs.ValueKind == JsonValueKind.Array)
        {
            foreach (var song in songs.EnumerateArray())
            {
                var key = RadioSongKey(RadioString(song, "artist"), RadioString(song, "title"));
                if (RadioString(song, "id") != id && seen.Add(key))
                    library.Add(song.Clone());
                if (library.Count == count)
                    break;
            }
        }

        var external = deezerSongs
            .Where(song => (!isExternal || type != "song" || song.ExternalId != remoteId)
                && seen.Add(RadioSongKey(song.Artist, song.Title)))
            .Select(_responseBuilder.ConvertSongToJson)
            .ToList();

        var merged = new List<object>(count);
        for (var i = 0; merged.Count < count && (i < external.Count || i < library.Count); i++)
        {
            if (i < external.Count) merged.Add(external[i]);
            if (merged.Count < count && i < library.Count) merged.Add(library[i]);
        }

        return _responseBuilder.CreateJsonResponse(new Dictionary<string, object>
        {
            ["status"] = "ok",
            ["version"] = "1.16.1",
            [resultName] = new { song = merged }
        });
    }

    private async Task<(List<Song> Songs, (string Artist, string Title)? Seed)> GetDeezerRadioAsync(
        string? type, string? remoteId, Dictionary<string, string> parameters, int count)
    {
        try
        {
            var cancellationToken = HttpContext.RequestAborted;
            if (remoteId != null)
                return (await _metadataService.GetRadioAsync(type!, remoteId, count, cancellationToken), null);

            var (artist, title) = await ReadLibraryRadioSeedAsync("getSong", "song", "artist", parameters);
            if (string.IsNullOrWhiteSpace(artist))
                (artist, title) = await ReadLibraryRadioSeedAsync("getArtist", "artist", "name", parameters);
            if (string.IsNullOrWhiteSpace(artist))
                return ([], null);

            var artistKey = StringNormalizer.CreateComparisonKey(artist);
            var matches = await _metadataService.SearchArtistsAsync(artist, 5);
            var match = matches.FirstOrDefault(candidate =>
                StringNormalizer.CreateComparisonKey(candidate.Name) == artistKey);
            return (match?.ExternalId is { } artistId
                ? await _metadataService.GetRadioAsync("artist", artistId, count, cancellationToken)
                : [], (artist, title ?? ""));
        }
        catch (Exception ex) when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Deezer radio lookup failed");
            return ([], null);
        }
    }

    private async Task<(string? Artist, string? Title)> ReadLibraryRadioSeedAsync(
        string endpoint, string resultName, string artistField, Dictionary<string, string> parameters)
    {
        var result = await _proxyService.RelaySafeAsync($"rest/{endpoint}", parameters);
        using var document = ParseRadioResponse(result.Body);
        if (document?.RootElement.GetProperty("subsonic-response") is { } response
            && response.TryGetProperty(resultName, out var seed))
        {
            return (RadioString(seed, artistField), RadioString(seed, "title"));
        }
        return default;
    }

    private static JsonDocument? ParseRadioResponse(byte[]? body)
    {
        if (body == null) return null;
        try
        {
            var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("subsonic-response", out var response)
                && response.ValueKind == JsonValueKind.Object)
            {
                return document;
            }
            document.Dispose();
        }
        catch (JsonException)
        {
            // The upstream returned a non-JSON response.
        }
        return null;
    }

    private static string? RadioString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static (string Artist, string Title) RadioSongKey(string? artist, string? title) =>
        (StringNormalizer.CreateComparisonKey(artist), StringNormalizer.CreateComparisonKey(title));
}
