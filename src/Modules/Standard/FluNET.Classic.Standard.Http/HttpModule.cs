using FluNET.Classic.Core;
using System.Text;
using System.Text.Json.Nodes;

namespace FluNET.Classic.Standard.Http;

public enum HttpJsonRepresentation
{
    JSON
}

public sealed record HttpEndpoint
{
    public HttpEndpoint(Uri uri)
    {
        Uri = Validate(uri);
    }

    public HttpEndpoint(string value) : this(Parse(value)) { }

    public Uri Uri
    {
        get;
    }

    public override string ToString() => Uri.ToString();

    private static Uri Parse(string value)
    {
        Uri uri;
        try
        {
            uri = new(value, UriKind.Absolute);
        }
        catch (UriFormatException exception)
        {
            throw new FormatException("HTTP endpoint must be an absolute HTTP or HTTPS URI.", exception);
        }
        return Validate(uri);
    }

    private static Uri Validate(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri
            || (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            )
            throw new FormatException("HTTP endpoint must be an absolute HTTP or HTTPS URI.");
        return uri;
    }
}

public sealed record HttpStatus : IOkState
{
    public int Code
    {
        get;
    }

    public string? ReasonPhrase
    {
        get;
    }

    public HttpStatus(int code, string? reasonPhrase)
    {
        if (code is < 100 or > 599)
            throw new ArgumentOutOfRangeException(nameof(code), code, "HTTP status codes must be between 100 and 599.");

        Code = code;
        ReasonPhrase = reasonPhrase;
    }

    public bool IsOk => Code is >= 200 and <= 299;
    public override string ToString() => ReasonPhrase is { Length: > 0 } ? $"{Code} {ReasonPhrase}" : Code.ToString();
}

public sealed record HttpHeaders
{
    public IReadOnlyDictionary<string, string[]> Values
    {
        get;
    }

    public HttpHeaders(IReadOnlyDictionary<string, string[]> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        Values = values
            .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.First().Key,
                group => group.SelectMany(x => x.Value).ToArray(),
                StringComparer.OrdinalIgnoreCase);
    }

    public bool TryGet(string name, out IReadOnlyList<string> values)
    {
        if (Values.TryGetValue(name, out string[]? found))
        {
            values = found;
            return true;
        }
        values = Array.Empty<string>();
        return false;
    }
}

public sealed record HttpResponse(HttpStatus Status, HttpHeaders Headers, byte[] Body, string? ContentType) : IOkState
{
    public bool IsOk => Status.IsOk;
    public string Text => Encoding.UTF8.GetString(Body);
}

public interface IEmailSender
{
    ValueTask SendAsync(string to, string message, CancellationToken cancellationToken = default);
}

public sealed class HttpModule : LanguageModule
{
    public override string Name => "http";
    public override IReadOnlyCollection<string> Dependencies => new[] { "json" };
    public override IReadOnlyCollection<QualifierDescriptor> Qualifiers => new QualifierDescriptor[]
    {
        new("qualifier:http-request", "REQUEST", typeof(HttpRequest)),
        new("qualifier:http-response", "RESPONSE", typeof(HttpResponse)),
        new("qualifier:http-status", "STATUS", typeof(HttpStatus)),
        new("qualifier:http-headers", "HEADERS", typeof(HttpHeaders)),
        new("qualifier:http-body", "BODY", typeof(byte[])),
        new("qualifier:http-etag", "ETAG", typeof(ETag)),
        new("qualifier:http-request-method", "METHOD", typeof(HttpMethodKind)),
        new("qualifier:http-request-endpoint", "ENDPOINT", typeof(HttpEndpoint)),
        new("qualifier:http-request-condition", "CONDITION", typeof(HttpCondition)),
        new("qualifier:http-status-code", "CODE", typeof(int)),
        new("qualifier:http-reason", "REASON", typeof(string)),
        new("qualifier:http-content-type", "CONTENTTYPE", typeof(string))
    };
}

[Qualifier("JSON")]
[RequiresCapability(StandardCapabilities.NetworkHttp)]
[ExecutionTrait(ExecutionTrait.LongRunning)]
public sealed class GetJsonHttp : Get<JsonNode, HttpEndpoint>, IAs<HttpJsonRepresentation>
{
    private readonly HttpClient _client;
    public GetJsonHttp([From, RoleAlias("AT")] HttpEndpoint from, [As] HttpJsonRepresentation @as = HttpJsonRepresentation.JSON, [FromServices] HttpClient client = null!) : base(from) => _client = client;
    protected override async ValueTask<JsonNode> ActAsync(HttpEndpoint from, CancellationToken cancellationToken)
    {
        string text = await _client.GetStringAsync(from.Uri, cancellationToken).ConfigureAwait(false);
        return JsonNode.Parse(text) ?? new JsonObject();
    }
}

[Qualifier("RESPONSE")]
[RequiresCapability(StandardCapabilities.Network)]
[ExecutionTrait(ExecutionTrait.LongRunning)]
public sealed class GetHttpResponse : Get<HttpResponse, HttpEndpoint>
{
    private readonly HttpClient _client;
    public GetHttpResponse([From, RoleAlias("AT")] HttpEndpoint from, [FromServices] HttpClient client = null!) : base(from) => _client = client;
    protected override async ValueTask<HttpResponse> ActAsync(HttpEndpoint from, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _client.GetAsync(from.Uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var values = response.Headers.Concat(response.Content.Headers)
            .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.SelectMany(v => v.Value).ToArray(), StringComparer.OrdinalIgnoreCase);
        return new(
            new HttpStatus((int)response.StatusCode, response.ReasonPhrase),
            new HttpHeaders(values),
            body,
            response.Content.Headers.ContentType?.MediaType);
    }
}

[Qualifier("STATUS")]
[ExecutionTrait(ExecutionTrait.Pure)]
public sealed class GetHttpStatus : Get<HttpStatus, HttpResponse>
{
    public GetHttpStatus([From] HttpResponse from) : base(from) { }
    protected override ValueTask<HttpStatus> ActAsync(HttpResponse from, CancellationToken cancellationToken) => ValueTask.FromResult(from.Status);
}

[Qualifier("HEADERS")]
[ExecutionTrait(ExecutionTrait.Pure)]
public sealed class GetHttpHeaders : Get<HttpHeaders, HttpResponse>
{
    public GetHttpHeaders([From] HttpResponse from) : base(from) { }
    protected override ValueTask<HttpHeaders> ActAsync(HttpResponse from, CancellationToken cancellationToken) => ValueTask.FromResult(from.Headers);
}

[Qualifier("BODY")]
[ExecutionTrait(ExecutionTrait.Pure)]
public sealed class GetHttpBody : Get<byte[], HttpResponse>
{
    public GetHttpBody([From] HttpResponse from) : base(from) { }
    protected override ValueTask<byte[]> ActAsync(HttpResponse from, CancellationToken cancellationToken) => ValueTask.FromResult(from.Body);
}

[Qualifier("CONTENTTYPE")]
[ExecutionTrait(ExecutionTrait.Pure)]
public sealed class GetHttpContentType : Get<string?, HttpResponse>
{
    public GetHttpContentType([From] HttpResponse from) : base(from) { }
    protected override ValueTask<string?> ActAsync(HttpResponse from, CancellationToken cancellationToken) => ValueTask.FromResult(from.ContentType);
}

[Qualifier("TEXT")]
[ExecutionTrait(ExecutionTrait.Pure)]
public sealed class GetHttpText : Get<string, HttpResponse>
{
    public GetHttpText([From] HttpResponse from) : base(from) { }
    protected override ValueTask<string> ActAsync(HttpResponse from, CancellationToken cancellationToken) => ValueTask.FromResult(from.Text);
}

[Qualifier("JSON")]
[ExecutionTrait(ExecutionTrait.Pure)]
public sealed class GetHttpJson : Get<JsonNode, HttpResponse>
{
    public GetHttpJson([From] HttpResponse from) : base(from) { }
    protected override ValueTask<JsonNode> ActAsync(HttpResponse from, CancellationToken cancellationToken) =>
        ValueTask.FromResult(JsonNode.Parse(from.Text) ?? new JsonObject());
}

[Qualifier("CODE")]
[ExecutionTrait(ExecutionTrait.Pure)]
public sealed class GetHttpStatusCode : Get<int, HttpStatus>
{
    public GetHttpStatusCode([From] HttpStatus from) : base(from) { }
    protected override ValueTask<int> ActAsync(HttpStatus from, CancellationToken cancellationToken) => ValueTask.FromResult(from.Code);
}

[Qualifier("REASON")]
[ExecutionTrait(ExecutionTrait.Pure)]
public sealed class GetHttpStatusReason : Get<string?, HttpStatus>
{
    public GetHttpStatusReason([From] HttpStatus from) : base(from) { }
    protected override ValueTask<string?> ActAsync(HttpStatus from, CancellationToken cancellationToken) => ValueTask.FromResult(from.ReasonPhrase);
}

[Verb("DOWNLOAD")]
[Qualifier("BINARY")]
[ExecutionTrait(ExecutionTrait.LongRunning)]
public sealed class DownloadFile : IVerb<byte[]>, IDownload, IFrom<HttpEndpoint>, ITo<FileInfo>
{
    private readonly HttpEndpoint _from;
    private readonly FileInfo? _to;
    private readonly HttpClient _client;
    public DownloadFile([From] HttpEndpoint from, [To] FileInfo? to = null, [FromServices] HttpClient client = null!)
    {
        _from = from;
        _to = to;
        _client = client;
    }
    public async ValueTask<byte[]> ExecuteAsync(VerbExecutionContext context, CancellationToken cancellationToken = default)
    {
        byte[] data = await _client.GetByteArrayAsync(_from.Uri, cancellationToken).ConfigureAwait(false);
        if (_to is not null)
            using (await FileWriteLock.AcquireAsync(_to.FullName, cancellationToken).ConfigureAwait(false))
                await File.WriteAllBytesAsync(_to.FullName, data, cancellationToken).ConfigureAwait(false);
        return data;
    }
}

[Verb("POST")]
[Qualifier("JSON")]
[RequiresCapability(StandardCapabilities.Network)]
[ExecutionTrait(ExecutionTrait.LongRunning)]
public sealed class PostJson : IVerb<JsonNode>, IPost, IWhat<JsonNode>, ITo<HttpEndpoint>
{
    private readonly JsonNode _body;
    private readonly HttpEndpoint _to;
    private readonly HttpClient _client;
    public PostJson([What] JsonNode body, [To] HttpEndpoint to, [FromServices] HttpClient client)
    {
        _body = body;
        _to = to;
        _client = client;
    }
    public async ValueTask<JsonNode> ExecuteAsync(VerbExecutionContext context, CancellationToken cancellationToken = default)
    {
        using var content = new StringContent(_body.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await _client.PostAsync(_to.Uri, content, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonNode.Parse(text) ?? new JsonObject { ["status"] = (int)response.StatusCode };
    }
}

[Verb("SEND")]
[Qualifier("TEXT")]
[RequiresCapability(StandardCapabilities.EmailSend)]
[ExecutionTrait(ExecutionTrait.LongRunning)]
public sealed class SendEmail : IVerb<string>, ISend, IWhat<string>, ITo<string>
{
    private readonly string _message;
    private readonly string _to;
    private readonly IEmailSender _sender;
    public SendEmail([What] string message, [To] string to, [FromServices] IEmailSender sender)
    {
        _message = message;
        _to = to;
        _sender = sender;
    }
    public async ValueTask<string> ExecuteAsync(VerbExecutionContext context, CancellationToken cancellationToken = default)
    {
        await _sender.SendAsync(_to, _message, cancellationToken).ConfigureAwait(false);
        return _message;
    }
}
