using FluentAssertions;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Psps.Server.OpenApi;

namespace Psps.Server.Tests.Docs;

/// <summary>M12.8: <see cref="PspsOpenApiDocumentTransformer"/> sorts <c>document.Tags</c> into a
/// <see cref="SortedSet{T}"/> ordered by name. A sorted set treats two tags its comparer calls equal as one and
/// silently keeps the first, so two distinct tags that share a name (say, one with a description and one
/// without) would lose one of them with no trace. The transformer refuses that case loudly instead.</summary>
public sealed class PspsOpenApiDocumentTransformerTests
{
    [Fact]
    public async Task Two_distinct_tags_with_one_name_fail_loudly()
    {
        var document = new OpenApiDocument
        {
            Info = new OpenApiInfo(),
            Tags = new HashSet<OpenApiTag>(ReferenceEqualityComparer.Instance)
            {
                new() { Name = "files", Description = "one" },
                new() { Name = "files", Description = "two" },
                new() { Name = "shares" },
            },
        };

        var act = () => new PspsOpenApiDocumentTransformer().TransformAsync(document, Context(), TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*'files'*");
    }

    [Fact]
    public async Task Tags_come_out_sorted_by_name()
    {
        var document = new OpenApiDocument
        {
            Info = new OpenApiInfo(),
            Tags = new HashSet<OpenApiTag>(ReferenceEqualityComparer.Instance)
            {
                new() { Name = "shares" },
                new() { Name = "Status" },
                new() { Name = "files" },
                new() { Name = "uploads" },
            },
        };

        await new PspsOpenApiDocumentTransformer().TransformAsync(document, Context(), TestContext.Current.CancellationToken);

        document.Tags!.Select(t => t.Name).Should().Equal("Status", "files", "shares", "uploads");
    }

    private static OpenApiDocumentTransformerContext Context() => new()
    {
        DocumentName = "v1",
        DescriptionGroups = [],
        ApplicationServices = new ServiceCollection().BuildServiceProvider(),
    };
}
