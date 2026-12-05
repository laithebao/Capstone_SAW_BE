# Delivery address map

Delivery checkout uses VIETMAP's Vietnam data for the vector street map, Autocomplete v4, Place v4 and Reverse v4. No other map provider is used as a fallback. Existing manually entered delivery addresses remain supported.

Configure these values in local ignored `appsettings.Development.json` or deployment environment variables:

| Configuration | Environment variable | Purpose |
| --- | --- | --- |
| `Maps:VietMap:ApiKey` | `Maps__VietMap__ApiKey` | Backend address API key |
| `Maps:VietMap:BrowserKey` | `Maps__VietMap__BrowserKey` | Browser map display key |

Use a browser key restricted to the application's HTTP referers (localhost and the deployed frontend domain) with map-display access. It is visible in browser map requests by design. Prefer a separate backend key for Autocomplete/Place/Reverse, restricted by server IP where supported. Never commit actual keys. The example configuration contains blank placeholders. Without configuration the map displays an explanatory message and checkout still allows manual address entry.

The backend fixes its upstream origin to `https://maps.vietmap.vn`; user input cannot override it. Address calls require a completed Distributor profile and Distributor authorization. Requests are serialized, cached for 12 hours (128 entries), limited to 1 MB responses, and time out after 10 seconds. HTTP client request logging is disabled for this named client because provider URLs carry the key. Provider failures return a generic message without keys or raw provider responses.

The map keeps Vietnam viewport bounds and zoom restrictions. Coordinates returned by VIETMAP must be in that extent and include Vietnamese administrative metadata. These bounds are a map viewport, not an exact national boundary polygon; manually typed addresses are not geocoded automatically.

Official references:

- [Map and Leaflet integration](https://maps.vietmap.vn/docs/map-api/tilemap-leaflet/)
- [Autocomplete v4](https://maps.vietmap.vn/docs/map-api/autocomplete-version/autocomplete-v4/)
- [Place v4](https://maps.vietmap.vn/docs/map-api/place-v4/)
- [Reverse v4](https://maps.vietmap.vn/docs/map-api/reverse-version/reverse-v4/)
