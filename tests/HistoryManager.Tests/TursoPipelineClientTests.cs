using System.Net;
using System.Text;
using HistoryManager.Infrastructure.Turso;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HistoryManager.Tests;

public sealed class TursoPipelineClientTests
{
    [Fact]
    public void UriValidator_NormalizesLibSqlAndRejectsUnsafeUrls()
    {
        var uri = TursoUriValidator.NormalizeToPipelineUri("libsql://my-db-org.turso.io");
        Assert.Equal("https://my-db-org.turso.io/v2/pipeline", uri.AbsoluteUri);

        Assert.Throws<ArgumentException>(() => TursoUriValidator.NormalizeToPipelineUri("http://insecure.turso.io"));
        Assert.Throws<ArgumentException>(() => TursoUriValidator.NormalizeToPipelineUri("https://user:pass@my-db.turso.io"));
        Assert.Throws<ArgumentException>(() => TursoUriValidator.NormalizeToPipelineUri(""));
    }

    [Fact]
    public async Task ExecutePipeline_Http200WithItemError_ThrowsSqlError()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"results":[{"type":"error","error":{"message":"UNIQUE constraint failed"}}]}""",
                Encoding.UTF8,
                "application/json")
        });

        var client = new TursoPipelineClient(new HttpClient(handler), NullLogger<TursoPipelineClient>.Instance);
        var uri = new Uri("https://example.turso.io/v2/pipeline");

        var ex = await Assert.ThrowsAsync<TursoException>(() =>
            client.ExecutePipelineAsync(uri, "secret-token", [new TursoStatement("INSERT INTO visits VALUES (?)", [TursoArg.Text("x")])]));

        Assert.Equal(TursoErrorKind.SqlError, ex.Kind);
    }

    [Fact]
    public async Task ExecutePipeline_Http401_ThrowsAuthFailed()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var client = new TursoPipelineClient(new HttpClient(handler), NullLogger<TursoPipelineClient>.Instance);
        var uri = new Uri("https://example.turso.io/v2/pipeline");

        var ex = await Assert.ThrowsAsync<TursoException>(() =>
            client.ExecutePipelineAsync(uri, "bad-token", [new TursoStatement("SELECT 1")]));

        Assert.Equal(TursoErrorKind.AuthFailed, ex.Kind);
        Assert.Equal(401, ex.HttpStatusCode);
    }

    [Fact]
    public async Task ExecuteTransaction_UsesConditionalBatch_AndThrowsOnStepError()
    {
        string? capturedBody = null;

        var handler = new StubHttpMessageHandler(req =>
        {
            capturedBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"results":[{"type":"ok","response":{"type":"batch","result":{"step_results":[{},{},null,null,{}],"step_errors":[null,null,{"message":"CHECK constraint failed"},null,null]}}},{"type":"ok","response":{"type":"close"}}]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var client = new TursoPipelineClient(new HttpClient(handler), NullLogger<TursoPipelineClient>.Instance);
        var uri = new Uri("https://example.turso.io/v2/pipeline");

        var ex = await Assert.ThrowsAsync<TursoException>(() =>
            client.ExecuteTransactionAsync(uri, "token", [
                new TursoStatement("INSERT INTO devices (id) VALUES (?)", [TursoArg.Text("d1")]),
                new TursoStatement("INSERT INTO devices (id) VALUES (?)", [TursoArg.Text("d2")])
            ]));

        Assert.Equal(TursoErrorKind.SqlError, ex.Kind);
        Assert.NotNull(capturedBody);
        Assert.Contains("\"type\":\"batch\"", capturedBody);
        Assert.Contains("BEGIN IMMEDIATE", capturedBody);
        Assert.Contains("COMMIT", capturedBody);
        Assert.Contains("ROLLBACK", capturedBody);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
