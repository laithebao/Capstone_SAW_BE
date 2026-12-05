using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using SAW.Application.Exceptions;

namespace SAW.Infrastructure.Maps;

public sealed record MapPlace(string DisplayName, double Latitude, double Longitude);
public sealed record MapSuggestion(string DisplayName, string ReferenceId);
public sealed record MapConfiguration(string Provider, bool Enabled, string? StyleUrl, string? Message);
public sealed class MapNotConfiguredException() : Exception("Bản đồ VIETMAP chưa được cấu hình. Bạn có thể nhập địa chỉ trực tiếp.");

public sealed class VietMapGeocoder(IHttpClientFactory clients, IConfiguration configuration) : IDisposable
{
    public const string ClientName = "Maps.VietMap";
    private const string Origin = "https://maps.vietmap.vn/";
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 128 });
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset nextRequest;

    // The geocoding key stays on the server. BrowserKey is a separate public,
    // referer-restricted key for VIETMAP's vector style/tiles.
    public MapConfiguration GetConfiguration()
    {
        var browserKey = configuration["Maps:VietMap:BrowserKey"]?.Trim();
        var enabled = !string.IsNullOrWhiteSpace(configuration["Maps:VietMap:ApiKey"]) && !string.IsNullOrWhiteSpace(browserKey);
        return new("VIETMAP", enabled, enabled ? Origin + "maps/styles/tm/style.json?apikey=" + Uri.EscapeDataString(browserKey!) : null,
            enabled ? null : new MapNotConfiguredException().Message);
    }

    public async Task<IReadOnlyList<MapSuggestion>> SearchAsync(string? query, CancellationToken ct)
    {
        var text = query?.Trim() ?? "";
        if (text.Length is < 3 or > 200 || text.Any(char.IsControl))
            throw new BadRequestException("Nhập địa điểm từ 3 đến 200 ký tự.");
        return ParseSuggestions(await LookupAsync("api/autocomplete/v4?display_type=1&text=" + Uri.EscapeDataString(text), ct));
    }

    public async Task<IReadOnlyList<MapPlace>> PlaceAsync(string? referenceId, CancellationToken ct)
    {
        var id = referenceId?.Trim() ?? "";
        if (id.Length is < 1 or > 2048 || id.Any(char.IsControl))
            throw new BadRequestException("Địa điểm đã chọn không hợp lệ. Vui lòng tìm lại địa chỉ.");
        var place = ParsePlace(await LookupAsync("api/place/v4?refid=" + Uri.EscapeDataString(id), ct));
        return place is null ? [] : [place];
    }

    public async Task<IReadOnlyList<MapPlace>> ReverseAsync(double latitude, double longitude, CancellationToken ct)
    {
        if (!WithinVietnamMap(latitude, longitude))
            throw new BadRequestException("Chỉ hỗ trợ chọn địa chỉ tại Việt Nam.");
        var root = await LookupAsync($"api/reverse/v4?display_type=1&lat={latitude.ToString("F6", CultureInfo.InvariantCulture)}&lng={longitude.ToString("F6", CultureInfo.InvariantCulture)}", ct);
        if (root.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid VIETMAP response.");
        return root.EnumerateArray().Take(5).Select(ParsePlace).OfType<MapPlace>().ToArray();
    }

    private static bool WithinVietnamMap(double latitude, double longitude) => double.IsFinite(latitude) && double.IsFinite(longitude)
        && latitude is >= 6 and <= 24 && longitude is >= 101 and <= 118;

    private async Task<JsonElement> LookupAsync(string path, CancellationToken ct)
    {
        var apiKey = configuration["Maps:VietMap:ApiKey"]?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey)) throw new MapNotConfiguredException();
        // Fixed origin; user input can only become an escaped query parameter.
        var url = new Uri(Origin + path + "&apikey=" + Uri.EscapeDataString(apiKey));
        if (cache.TryGetValue<JsonElement>(path, out var cached)) return cached;
        await gate.WaitAsync(ct);
        try
        {
            if (cache.TryGetValue<JsonElement>(path, out cached)) return cached;
            var delay = nextRequest - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            nextRequest = DateTimeOffset.UtcNow.AddSeconds(1);
            using var client = clients.CreateClient(ClientName);
            using var response = await client.GetAsync(url, ct);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var result = json.RootElement.Clone();
            // A 200 error object must not be cached as an empty search result.
            if (path.StartsWith("api/place/", StringComparison.Ordinal))
            { if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("lat", out _) || !result.TryGetProperty("lng", out _)) throw new JsonException("Invalid VIETMAP place response."); }
            else if (result.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid VIETMAP response.");
            cache.Set(path, result, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(12) });
            return result;
        }
        finally { gate.Release(); }
    }

    public static IReadOnlyList<MapSuggestion> ParseSuggestions(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid VIETMAP response.");
        var result = new List<MapSuggestion>();
        foreach (var item in root.EnumerateArray().Take(5))
        {
            var id = Text(item, "ref_id"); var label = Text(item, "display");
            if (id.Length is < 1 or > 2048 || id.Any(char.IsControl) || label.Length == 0 || !HasVietnamAdministration(item)) continue;
            result.Add(new(label[..Math.Min(500, label.Length)], id));
        }
        return result;
    }

    public static MapPlace? ParsePlace(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !HasVietnamAdministration(item)
            || !item.TryGetProperty("lat", out var latitude) || latitude.ValueKind != JsonValueKind.Number || !latitude.TryGetDouble(out var lat)
            || !item.TryGetProperty("lng", out var longitude) || longitude.ValueKind != JsonValueKind.Number || !longitude.TryGetDouble(out var lon)
            || !WithinVietnamMap(lat, lon)) return null;
        var label = Text(item, "display");
        return label.Length == 0 ? null : new(label[..Math.Min(500, label.Length)], lat, lon);
    }

    // VIETMAP's Vietnam-only APIs supply city_id on Place and province (type 0)
    // in boundaries on Autocomplete/Reverse; a display label alone isn't proof.
    private static bool HasVietnamAdministration(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return false;
        if (item.TryGetProperty("city_id", out var city) && city.TryGetInt32Safe(out var id) && id > 0) return true;
        return item.TryGetProperty("boundaries", out var boundaries) && boundaries.ValueKind == JsonValueKind.Array
            && boundaries.EnumerateArray().Any(b => b.ValueKind == JsonValueKind.Object
                && b.TryGetProperty("type", out var type) && type.TryGetInt32Safe(out var level) && level == 0
                && b.TryGetProperty("id", out var value) && value.TryGetInt32Safe(out var boundaryId) && boundaryId > 0);
    }
    private static string Text(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object
        && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() ?? "" : "";
    public void Dispose() { cache.Dispose(); gate.Dispose(); }
}

internal static class MapJsonExtensions
{
    public static bool TryGetInt32Safe(this JsonElement value, out int number)
    { number = 0; return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number); }
}
