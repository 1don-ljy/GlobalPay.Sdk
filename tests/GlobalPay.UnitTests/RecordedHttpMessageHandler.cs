using System.Net;
using System.Text;

namespace GlobalPay.UnitTests;

internal sealed class RecordedHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string, CancellationToken, HttpResponseMessage> _responder;

    public List<(HttpMethod Method, Uri Uri, string Body, Dictionary<string, string> Headers)> Requests { get; } = new();

    public RecordedHttpMessageHandler(Func<HttpRequestMessage, string, CancellationToken, HttpResponseMessage> responder)
    {
        _responder = responder;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        string body = request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers)
        {
            headers[h.Key] = string.Join(",", h.Value);
        }

        Requests.Add((request.Method, request.RequestUri!, body, headers));
        return _responder(request, body, cancellationToken);
    }

    public static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
}
