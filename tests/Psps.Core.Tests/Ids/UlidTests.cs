using System.Collections.Concurrent;
using FluentAssertions;
using Psps.Core.Ids;

namespace Psps.Core.Tests.Ids;

public sealed class UlidTests
{
    [Fact]
    public void NewString_returns_26_characters()
    {
        Ulid.NewString().Should().HaveLength(26);
    }

    [Fact]
    public void NewString_uses_only_crockford_base32_alphabet()
    {
        var value = Ulid.NewString();

        value.Should().MatchRegex("^[0-9A-HJKMNP-TV-Z]{26}$");
    }

    [Fact]
    public void NewString_is_sortable_across_time()
    {
        var first = Ulid.NewString();
        Thread.Sleep(5);
        var second = Ulid.NewString();

        string.CompareOrdinal(first, second).Should().BeLessThan(0);
    }

    [Fact]
    public void NewString_is_monotonic_in_a_tight_loop()
    {
        var values = new List<string>(10_000);
        for (var i = 0; i < 10_000; i++)
        {
            values.Add(Ulid.NewString());
        }

        for (var i = 1; i < values.Count; i++)
        {
            string.CompareOrdinal(values[i - 1], values[i]).Should().BeLessThan(0);
        }
    }

    [Fact]
    public void NewString_values_are_unique_under_concurrency()
    {
        var bag = new ConcurrentBag<string>();

        Parallel.For(0, 5_000, _ => bag.Add(Ulid.NewString()));

        bag.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Id_New_prefixes_the_ulid_with_the_given_type_prefix()
    {
        var id = Id.New(Id.Node);

        id.Should().StartWith("n_");
        id["n_".Length..].Should().HaveLength(26);
    }
}
