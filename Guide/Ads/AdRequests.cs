using System.Net;
using System.Text;
using System.Text.Json;
using Guide.Streaming;
using static Guide.Streaming.HttpJson;

namespace Guide.Ads;

// The requests of the ads on the port of the stream. Each answer that succeeds has the ads as JSON. A change shows
// in the next picture of the guide, so the answer to a POST can show the state before the change.
//
// GET /ads: the current ad, the time to the next ad, and the names of the ads.
// POST /ads/next: shows the next ad now.
// POST /ads/show with {"name": "01-pizza"}: shows this ad now.
// POST /ads/clear: removes the ad. The next ad shows after the interval.
public sealed class AdRequests(AdRotation ads) : IStreamRequests
{
    public string Prefix => "ads";

    public void Answer(HttpListenerContext context, string name)
    {
        var response = context.Response;
        try
        {
            switch (context.Request.HttpMethod, name.TrimEnd('/'))
            {
                case ("GET", "ads"):
                    break;
                case ("POST", "ads/next"):
                    ads.Next();
                    break;
                case ("POST", "ads/clear"):
                    ads.Clear();
                    break;
                case ("POST", "ads/show"):
                {
                    using var document = ReadJson(context);
                    if (!document.RootElement.TryGetProperty("name", out var adName) ||
                        adName.ValueKind != JsonValueKind.String)
                        throw new FormatException("The request needs \"name\": the name of an ad, for example \"01-pizza\".");

                    if (!ads.Show(adName.GetString()!))
                    {
                        SendError(response, 404, $"No ad has the name \"{adName.GetString()}\".");
                        return;
                    }

                    break;
                }
                default:
                    SendError(response, 404, "Use GET /ads, POST /ads/next, POST /ads/show or POST /ads/clear.");
                    return;
            }

            Send(response, "application/json", Encoding.UTF8.GetBytes(ads.ToJson()));
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
        {
            SendError(response, 400, e.Message);
        }
    }
}
