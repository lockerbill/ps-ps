using System.Text;
using System.Xml;

namespace Psps.Server.Api.S3;

/// <summary>S3 response bodies, written with <see cref="XmlWriter"/> and nothing else (DS §10.2): no
/// serialiser, no reflection, so the element names and the namespace are exactly what S3 emits and are
/// visible in the code that writes them.
///
/// <para>The document is built in memory before a byte reaches the response. S3 XML bodies are bounded — a
/// listing is at most 1000 keys — and buffering them is what lets the response carry a correct
/// <c>Content-Length</c> and what keeps the write off the synchronous path Kestrel forbids
/// (<c>AllowSynchronousIO=false</c>). Object <em>payloads</em> never come through here.</para></summary>
public static class S3Xml
{
    public const string Ns = "http://s3.amazonaws.com/doc/2006-03-01/";

    private static readonly XmlWriterSettings Settings = new()
    {
        Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        Indent = false,
        OmitXmlDeclaration = false,
        NewLineHandling = NewLineHandling.None,
        CloseOutput = false,
    };

    /// <summary>An <see cref="XmlWriter"/> over <paramref name="stream"/> with the S3 settings: UTF-8, no
    /// BOM, declaration included, no indentation. The caller writes the document and disposes the writer.</summary>
    public static XmlWriter Begin(Stream stream) => XmlWriter.Create(stream, Settings);

    /// <summary>Renders <paramref name="body"/> into the response with the given status. The writer starts
    /// before any element, so <paramref name="body"/> writes the root element itself — normally with
    /// <see cref="Ns"/> as its default namespace.</summary>
    public static async Task WriteAsync(
        HttpResponse response,
        Action<XmlWriter> body,
        int status = 200,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(body);

        var bytes = Render(body);

        response.StatusCode = status;
        response.ContentType = "application/xml";

        // HEAD must answer with the headers of the GET, body excluded — Content-Length included.
        response.ContentLength = bytes.Length;
        if (HttpMethods.IsHead(response.HttpContext.Request.Method))
        {
            return;
        }

        await response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    /// <summary>The rendered document as UTF-8 bytes. Separate from <see cref="WriteAsync"/> so an error
    /// body can be built the same way without an <see cref="HttpResponse"/> in hand.</summary>
    public static byte[] Render(Action<XmlWriter> body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var buffer = new MemoryStream();
        using (var writer = Begin(buffer))
        {
            body(writer);
            writer.Flush();
        }

        return buffer.ToArray();
    }

    /// <summary>Writes <c>&lt;name&gt;value&lt;/name&gt;</c>, or nothing at all when the value is null.</summary>
    public static void Element(XmlWriter writer, string name, string? value)
    {
        ArgumentNullException.ThrowIfNull(writer);

        if (value is not null)
        {
            writer.WriteElementString(name, value);
        }
    }
}
