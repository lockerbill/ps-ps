using System.Globalization;
using System.Text;

namespace Psps.Server.Api.S3;

/// <summary>The S3 XML error body (FS §14.3):
/// <c>&lt;Error&gt;&lt;Code/&gt;&lt;Message/&gt;&lt;Resource/&gt;&lt;RequestId/&gt;…&lt;/Error&gt;</c>.
/// Unlike every other S3 document this one carries no namespace, which is what S3 itself emits and what the
/// SDKs parse.</summary>
public static class S3ErrorWriter
{
    public static async Task WriteAsync(HttpContext http, S3Exception error, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(error);

        if (http.Response.HasStarted)
        {
            // The body is already on the wire; the only honest thing left is to cut the connection so the
            // client sees a truncated response rather than a complete-looking wrong one. The client is
            // therefore never told WHY, which is why S3Router logs every error it maps before calling here.
            http.Abort();
            return;
        }

        var requestId = http.TraceIdentifier;
        S3Headers.Apply(http.Response, requestId);

        http.Response.StatusCode = error.Status;
        http.Response.ContentType = "application/xml";

        if (error.Status == StatusCodes.Status503ServiceUnavailable)
        {
            http.Response.Headers.RetryAfter = "1";
        }

        var bytes = S3Xml.Render(writer =>
        {
            writer.WriteStartElement("Error");
            S3Xml.Element(writer, "Code", error.Code);
            S3Xml.Element(writer, "Message", error.Message);
            S3Xml.Element(writer, "Resource", error.Resource ?? http.Request.Path.Value);
            S3Xml.Element(writer, "RequestId", requestId);

            if (error.Extra is not null)
            {
                foreach (var (name, value) in error.Extra)
                {
                    S3Xml.Element(writer, name, value);
                }
            }

            writer.WriteEndElement();
        });

        http.Response.ContentLength = bytes.Length;

        // A HEAD response must carry the same headers as the GET and no body at all, so the status is the
        // whole answer — which is why HeadObject/HeadBucket errors are indistinguishable beyond their code.
        if (HttpMethods.IsHead(http.Request.Method))
        {
            return;
        }

        await http.Response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    /// <summary>Hex bytes of <paramref name="value"/>, space separated — the form S3 puts in
    /// <c>&lt;StringToSignBytes&gt;</c> so a client can spot an invisible difference (a stray CR, a
    /// non-breaking space) in what it signed.</summary>
    public static string HexBytes(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var bytes = Encoding.UTF8.GetBytes(value);
        return string.Join(' ', bytes.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
    }
}
