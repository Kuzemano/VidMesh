using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace VidMesh.Shared;

/// <summary>
/// Endpoint filter (receiving side): rejects requests that don't carry the correct
/// X-Cluster-Key header with 401. Attach it with <c>.RequireClusterKey()</c>.
/// </summary>
public class ClusterKeyFilter(IOptions<ClusterOptions> options) : IEndpointFilter
{
    private readonly byte[] _expected = Encoding.UTF8.GetBytes(options.Value.Key);

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        // Fail closed: if no key is configured, nothing can be authenticated.
        if (_expected.Length > 0 &&
            context.HttpContext.Request.Headers.TryGetValue(ClusterOptions.HeaderName, out var values) &&
            values.Count == 1)
        {
            var provided = Encoding.UTF8.GetBytes(values[0] ?? "");

            // Constant-time compare, so response timing can't leak the key.
            if (CryptographicOperations.FixedTimeEquals(provided, _expected))
                return await next(context);
        }

        return TypedResults.Json(new ErrorResponse("missing or invalid cluster key"), statusCode: StatusCodes.Status401Unauthorized);
    }
}
