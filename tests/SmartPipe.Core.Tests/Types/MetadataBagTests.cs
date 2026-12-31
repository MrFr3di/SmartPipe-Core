using System.Text.Json;
using FluentAssertions;
using SmartPipe.Core;

namespace SmartPipe.Core.Tests.Types;

public class MetadataBagTests
{
    [Fact]
    public void Empty_ShouldBeReusableSingleton()
    {
        MetadataBag.Empty.AsReadOnlyDictionary().Should().BeEmpty();
    }

    [Fact]
    public void Set_ShouldReturnNewBagWithoutMutatingOriginal()
    {
        var original = MetadataBag.Empty;

        var updated = original.Set("trace", "abc");

        original.Contains("trace").Should().BeFalse();
        updated.GetString("trace").Should().Be("abc");
    }

    [Fact]
    public void From_ShouldCopyInputDictionary()
    {
        var source = new Dictionary<string, string> { ["a"] = "1" };

        var bag = MetadataBag.From(source);
        source["a"] = "2";

        bag.GetString("a").Should().Be("1");
    }

    [Fact]
    public void Constructor_ShouldCopyInputDictionaryWithOrdinalKeys()
    {
        var source = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Key"] = "original",
        };

        var bag = new MetadataBag(source);
        source["Key"] = "changed";

        bag.GetString("Key").Should().Be("original");
        bag.GetString("key").Should().BeNull();
    }

    [Fact]
    public void Set_ShouldKeepPreviousBagsAndTreatDifferentlyCasedKeysAsDistinct()
    {
        var original = MetadataBag.Empty.Set("key", "original");

        var updated = original.Set("key", "updated");
        var extended = updated.Set("Key", "added");
        var copy = extended.ToDictionary();
        copy["key"] = "changed";
        copy.Remove("Key");

        original.GetString("key").Should().Be("original");
        updated.Items.Should().ContainSingle();
        updated.GetString("key").Should().Be("updated");
        extended.Items.Should().HaveCount(2);
        extended.GetString("key").Should().Be("updated");
        extended.GetString("Key").Should().Be("added");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Set_ShouldRejectInvalidKeys(string? key)
    {
        Assert.ThrowsAny<ArgumentException>(() => MetadataBag.Empty.Set(key!, "value"));
    }

    [Fact]
    public void Set_ShouldRejectNullValues()
    {
        Assert.Throws<ArgumentNullException>("value", () => MetadataBag.Empty.Set("key", null!));
    }

    [Theory]
    [InlineData(null, """{"Items":{}}""")]
    [InlineData("value", """{"Items":{"key":"value"}}""")]
    public void Json_ShouldKeepItemsShapeAndRoundTrip(string? value, string expectedJson)
    {
        var bag = value is null ? new MetadataBag(null) : MetadataBag.Empty.Set("key", value);

        var json = JsonSerializer.Serialize(bag);
        var restored = JsonSerializer.Deserialize<MetadataBag>(json);

        json.Should().Be(expectedJson);
        restored.Should().NotBeNull();
        restored!.Items.Should().Equal(bag.Items);
    }

    [Fact]
    public async Task ConcurrentReadersAndClones_PublishOneReadOnlyViewAndKeepSourceIsolated()
    {
        var original = MetadataBag.Empty.Set("id", "original");
        var readers = await Task.WhenAll(Enumerable.Range(1, 32).Select(index => Task.Run(() =>
        {
            var view = original.Items;
            var cloned = original.Set("id", index.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var copy = original.ToDictionary();
            copy.Clear();
            return (view, cloned);
        }, TestContext.Current.CancellationToken)));

        Assert.All(readers, result =>
        {
            Assert.Same(original.AsReadOnlyDictionary(), result.view);
            Assert.NotSame(result.view, result.cloned.Items);
            Assert.Equal("original", result.view["id"]);
        });
        Assert.Equal(32, readers.Select(result => result.cloned.GetString("id")).Distinct().Count());
        var dictionary = Assert.IsAssignableFrom<IDictionary<string, string>>(original.Items);
        Assert.Throws<NotSupportedException>(() => dictionary["id"] = "changed");
        Assert.Equal("original", original.GetString("id"));
    }
}
