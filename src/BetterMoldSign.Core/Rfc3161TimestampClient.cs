using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;

namespace BetterMoldSign.Core;

public sealed class Rfc3161TimestampClient
{
    private const int MaxResponseBytes = 1_048_576;
    private readonly HttpClient _httpClient;
    private readonly Uri _endpoint;

    public Rfc3161TimestampClient(HttpClient httpClient, Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Fragment))
            throw new ArgumentException("The timestamp endpoint must be an absolute HTTP(S) URI without credentials or fragment.", nameof(endpoint));
        _httpClient = httpClient;
        _endpoint = endpoint;
    }

    public byte[] GetTimestamp(byte[] data) => GetTimestampAsync(data).GetAwaiter().GetResult();

    public async Task<byte[]> GetTimestampAsync(byte[] data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        var request = Rfc3161TimestampRequest.CreateFromData(data, HashAlgorithmName.SHA256,
            nonce: RandomNumberGenerator.GetBytes(16), requestSignerCertificates: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var message = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        message.Content = new ByteArrayContent(request.Encode());
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/timestamp-query");
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/timestamp-reply"));
        using var response = await _httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/timestamp-reply", StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("The timestamp service returned an unexpected media type.");
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
            throw new CryptographicException("The timestamp response exceeds the size limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var body = new MemoryStream();
        byte[] buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) != 0)
        {
            if (body.Length + read > MaxResponseBytes) throw new CryptographicException("The timestamp response exceeds the size limit.");
            body.Write(buffer, 0, read);
        }
        byte[] encodedResponse = body.ToArray();
        Rfc3161TimestampToken token = request.ProcessResponse(encodedResponse, out int consumed);
        if (consumed != encodedResponse.Length) throw new CryptographicException("The timestamp response contains trailing data.");
        byte[] encodedToken = token.AsSignedCms().Encode();
        ValidateToken(encodedToken, data);
        return encodedToken;
    }

    public static void ValidateToken(byte[] encodedToken, byte[] data)
    {
        if (encodedToken.Length > MaxResponseBytes ||
            !Rfc3161TimestampToken.TryDecode(encodedToken, out var token, out int consumed) || consumed != encodedToken.Length ||
            !token.VerifySignatureForData(data, out X509Certificate2? signer) || signer is null)
            throw new CryptographicException("The timestamp token does not authenticate the requested data.");
        using (signer)
        using (var chain = new X509Chain())
        {
            if ((token.TokenInfo.Timestamp - DateTimeOffset.UtcNow).Duration() > TimeSpan.FromMinutes(5))
                throw new CryptographicException("The timestamp time is outside the allowed clock tolerance.");
            chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;
            chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
            chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(3);
            chain.ChainPolicy.VerificationTime = token.TokenInfo.Timestamp.UtcDateTime;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.8"));
            chain.ChainPolicy.ExtraStore.AddRange(token.AsSignedCms().Certificates);
            if (!chain.Build(signer)) throw new CryptographicException("The timestamp authority certificate is not trusted or its revocation status is unavailable.");
        }
    }
}
