using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace HistoryManager.Infrastructure.Turso;

public interface ITursoPipelineClient
{
    Task<IReadOnlyList<TursoExecuteResult>> ExecutePipelineAsync(
        Uri pipelineUri,
        string authToken,
        IReadOnlyList<TursoStatement> statements,
        CancellationToken ct = default);

    Task ExecuteTransactionAsync(
        Uri pipelineUri,
        string authToken,
        IReadOnlyList<TursoStatement> statements,
        CancellationToken ct = default);
}

/// <summary>
/// Turso libSQL HTTPS v2 pipeline client.
/// - Per-request Bearer token (never mutates shared DefaultRequestHeaders)
/// - Disallows automatic cross-origin Authorization forwarding
/// - Inspects every result item even on HTTP 200
/// - Explicit BEGIN IMMEDIATE ... COMMIT with ROLLBACK on error
/// </summary>
public sealed class TursoPipelineClient : ITursoPipelineClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<TursoPipelineClient> _logger;

    public TursoPipelineClient(HttpClient httpClient, ILogger<TursoPipelineClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<IReadOnlyList<TursoExecuteResult>> ExecutePipelineAsync(
        Uri pipelineUri,
        string authToken,
        IReadOnlyList<TursoStatement> statements,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pipelineUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(authToken);
        ArgumentNullException.ThrowIfNull(statements);

        var (results, _) = await SendPipelineCoreAsync(pipelineUri, authToken, baton: null, statements, closeStream: true, ct);
        return results;
    }

    /// <summary>
    /// Executes statements inside an atomic BEGIN IMMEDIATE ... COMMIT transaction
    /// using Turso v2 pipeline conditional 'batch' execution.
    /// Each step runs only if the previous step succeeded; COMMIT runs only if all
    /// statements succeeded; otherwise ROLLBACK runs automatically server-side.
    /// </summary>
    public async Task ExecuteTransactionAsync(
        Uri pipelineUri,
        string authToken,
        IReadOnlyList<TursoStatement> statements,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pipelineUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(authToken);
        ArgumentNullException.ThrowIfNull(statements);

        if (statements.Count == 0)
            return;

        var steps = new JsonArray();

        // Step 0: BEGIN IMMEDIATE
        steps.Add(new JsonObject
        {
            ["stmt"] = BuildStmtObject(new TursoStatement("BEGIN IMMEDIATE"))
        });

        // Steps 1..N: user statements, each gated on previous step succeeding
        for (var i = 0; i < statements.Count; i++)
        {
            steps.Add(new JsonObject
            {
                ["stmt"] = BuildStmtObject(statements[i]),
                ["condition"] = new JsonObject
                {
                    ["type"] = "ok",
                    ["step"] = i
                }
            });
        }

        var lastDataStep = statements.Count;

        // Step N+1: COMMIT only if lastDataStep succeeded
        steps.Add(new JsonObject
        {
            ["stmt"] = BuildStmtObject(new TursoStatement("COMMIT")),
            ["condition"] = new JsonObject
            {
                ["type"] = "ok",
                ["step"] = lastDataStep
            }
        });

        // Step N+2: ROLLBACK if lastDataStep did not succeed (and BEGIN succeeded)
        steps.Add(new JsonObject
        {
            ["stmt"] = BuildStmtObject(new TursoStatement("ROLLBACK")),
            ["condition"] = new JsonObject
            {
                ["type"] = "and",
                ["conds"] = new JsonArray
                {
                    new JsonObject { ["type"] = "ok", ["step"] = 0 },
                    new JsonObject
                    {
                        ["type"] = "not",
                        ["cond"] = new JsonObject { ["type"] = "ok", ["step"] = lastDataStep }
                    }
                }
            }
        });

        var payloadObj = new JsonObject
        {
            ["requests"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "batch",
                    ["batch"] = new JsonObject
                    {
                        ["steps"] = steps
                    }
                },
                new JsonObject { ["type"] = "close" }
            }
        };

        var body = await SendRawJsonAsync(pipelineUri, authToken, payloadObj.ToJsonString(), ct);
        ParseBatchTransactionResponse(body);
    }

    private static JsonObject BuildStmtObject(TursoStatement stmt)
    {
        var stmtObj = new JsonObject
        {
            ["sql"] = stmt.Sql
        };

        if (stmt.Args is { Count: > 0 })
        {
            var argsArray = new JsonArray();
            foreach (var arg in stmt.Args)
            {
                var argObj = new JsonObject { ["type"] = arg.Type };
                if (arg.Value is not null)
                {
                    argObj["value"] = JsonValue.Create(arg.Value);
                }
                argsArray.Add(argObj);
            }
            stmtObj["args"] = argsArray;
        }

        return stmtObj;
    }

    private async Task<string> SendRawJsonAsync(
        Uri pipelineUri,
        string authToken,
        string jsonPayload,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, pipelineUri)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new TursoException(TursoErrorKind.Network, "Network error communicating with Turso.", innerException: ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TursoException(TursoErrorKind.Network, "Request to Turso timed out.", innerException: ex);
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new TursoException(
                    TursoErrorKind.AuthFailed,
                    $"Turso authentication failed ({(int)response.StatusCode}). Please re-authorize.",
                    (int)response.StatusCode);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retryAfter = response.Headers.RetryAfter?.Delta;
                throw new TursoException(
                    TursoErrorKind.RateLimited,
                    "Turso rate limit exceeded (429).",
                    429,
                    retryAfter);
            }

            if ((int)response.StatusCode >= 500)
            {
                throw new TursoException(
                    TursoErrorKind.TransientServer,
                    $"Turso server error ({(int)response.StatusCode}).",
                    (int)response.StatusCode);
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new TursoException(
                    TursoErrorKind.SqlError,
                    $"Turso request failed with HTTP {(int)response.StatusCode}.",
                    (int)response.StatusCode);
            }

            return body;
        }
    }

    private static void ParseBatchTransactionResponse(string json)
    {
        JsonNode? rootNode;
        try
        {
            rootNode = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new TursoException(TursoErrorKind.InvalidResponse, "Invalid JSON response from Turso.", innerException: ex);
        }

        if (rootNode is not JsonObject rootObj || rootObj["results"] is not JsonArray resultsArr || resultsArr.Count == 0)
        {
            throw new TursoException(TursoErrorKind.InvalidResponse, "Missing 'results' array in Turso batch response.");
        }

        var batchItem = resultsArr[0] as JsonObject
            ?? throw new TursoException(TursoErrorKind.InvalidResponse, "Batch result item is not a JSON object.");

        if (string.Equals(batchItem["type"]?.GetValue<string>(), "error", StringComparison.OrdinalIgnoreCase))
        {
            var errMsg = batchItem["error"]?["message"]?.GetValue<string>() ?? "Unknown Turso batch error.";
            throw new TursoException(TursoErrorKind.SqlError, $"Turso batch error: {errMsg}");
        }

        var stepErrors = batchItem["response"]?["result"]?["step_errors"] as JsonArray;
        if (stepErrors is not null)
        {
            for (var i = 0; i < stepErrors.Count; i++)
            {
                if (stepErrors[i] is JsonObject errObj)
                {
                    var msg = errObj["message"]?.GetValue<string>() ?? "Unknown SQL step error.";
                    throw new TursoException(TursoErrorKind.SqlError, $"Turso transaction failed at step {i}: {msg}");
                }
            }
        }
    }

    private async Task<(IReadOnlyList<TursoExecuteResult> Results, string? Baton)> SendPipelineCoreAsync(
        Uri pipelineUri,
        string authToken,
        string? baton,
        IReadOnlyList<TursoStatement> statements,
        bool closeStream,
        CancellationToken ct)
    {
        var requestsArray = new JsonArray();
        foreach (var stmt in statements)
        {
            var stmtObj = new JsonObject
            {
                ["sql"] = stmt.Sql
            };

            if (stmt.Args is { Count: > 0 })
            {
                var argsArray = new JsonArray();
                foreach (var arg in stmt.Args)
                {
                    var argObj = new JsonObject { ["type"] = arg.Type };
                    if (arg.Value is not null)
                    {
                        argObj["value"] = JsonValue.Create(arg.Value);
                    }
                    argsArray.Add(argObj);
                }
                stmtObj["args"] = argsArray;
            }

            requestsArray.Add(new JsonObject
            {
                ["type"] = "execute",
                ["stmt"] = stmtObj
            });
        }

        if (closeStream)
        {
            requestsArray.Add(new JsonObject { ["type"] = "close" });
        }

        var payloadObj = new JsonObject
        {
            ["requests"] = requestsArray
        };

        if (!string.IsNullOrEmpty(baton))
        {
            payloadObj["baton"] = baton;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, pipelineUri)
        {
            Content = new StringContent(payloadObj.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new TursoException(TursoErrorKind.Network, "Network error communicating with Turso.", innerException: ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TursoException(TursoErrorKind.Network, "Request to Turso timed out.", innerException: ex);
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new TursoException(
                    TursoErrorKind.AuthFailed,
                    $"Turso authentication failed ({(int)response.StatusCode}). Please re-authorize.",
                    (int)response.StatusCode);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retryAfter = response.Headers.RetryAfter?.Delta;
                throw new TursoException(
                    TursoErrorKind.RateLimited,
                    "Turso rate limit exceeded (429).",
                    429,
                    retryAfter);
            }

            if ((int)response.StatusCode >= 500)
            {
                throw new TursoException(
                    TursoErrorKind.TransientServer,
                    $"Turso server error ({(int)response.StatusCode}).",
                    (int)response.StatusCode);
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new TursoException(
                    TursoErrorKind.SqlError,
                    $"Turso request failed with HTTP {(int)response.StatusCode}.",
                    (int)response.StatusCode);
            }

            return ParsePipelineResponse(body, statements.Count);
        }
    }

    private static (IReadOnlyList<TursoExecuteResult> Results, string? Baton) ParsePipelineResponse(
        string json,
        int expectedStatementCount)
    {
        JsonNode? rootNode;
        try
        {
            rootNode = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new TursoException(TursoErrorKind.InvalidResponse, "Invalid JSON response from Turso.", innerException: ex);
        }

        if (rootNode is not JsonObject rootObj || rootObj["results"] is not JsonArray resultsArr)
        {
            throw new TursoException(TursoErrorKind.InvalidResponse, "Missing 'results' array in Turso pipeline response.");
        }

        var nextBaton = rootObj["baton"]?.GetValue<string>();
        var parsedResults = new List<TursoExecuteResult>(expectedStatementCount);

        for (var i = 0; i < resultsArr.Count; i++)
        {
            var item = resultsArr[i] as JsonObject
                ?? throw new TursoException(TursoErrorKind.InvalidResponse, $"Result item {i} is not a JSON object.");

            var itemType = item["type"]?.GetValue<string>();
            if (string.Equals(itemType, "error", StringComparison.OrdinalIgnoreCase))
            {
                var errMsg = item["error"]?["message"]?.GetValue<string>() ?? "Unknown Turso SQL error.";
                throw new TursoException(TursoErrorKind.SqlError, $"Turso pipeline error at index {i}: {errMsg}");
            }

            if (i >= expectedStatementCount)
            {
                // Trailing 'close' response
                continue;
            }

            var resultNode = item["response"]?["result"] as JsonObject;
            var columns = new List<string>();
            var rows = new List<IReadOnlyList<string?>>();
            long affected = 0;

            if (resultNode is not null)
            {
                if (resultNode["cols"] is JsonArray colsArr)
                {
                    foreach (var col in colsArr)
                    {
                        columns.Add(col?["name"]?.GetValue<string>() ?? string.Empty);
                    }
                }

                if (resultNode["rows"] is JsonArray rowsArr)
                {
                    foreach (var rowNode in rowsArr)
                    {
                        if (rowNode is not JsonArray cells) continue;
                        var rowValues = new List<string?>(cells.Count);
                        foreach (var cell in cells)
                        {
                            var cellType = cell?["type"]?.GetValue<string>();
                            if (cellType == "null" || cell?["value"] is null)
                            {
                                rowValues.Add(null);
                            }
                            else
                            {
                                rowValues.Add(cell["value"]!.ToString());
                            }
                        }
                        rows.Add(rowValues);
                    }
                }

                if (resultNode["affected_row_count"] is JsonValue affectedVal && affectedVal.TryGetValue<long>(out var count))
                {
                    affected = count;
                }
            }

            parsedResults.Add(new TursoExecuteResult(columns, rows, affected));
        }

        return (parsedResults, nextBaton);
    }
}
