using TriSoftic.GrowthEngine.BuildingBlocks.Abstractions;
using TriSoftic.GrowthEngine.Modules.Planning;

namespace TriSoftic.GrowthEngine.Tests.Unit;

/// <summary>Feeds are untrusted text. Only a headline, an address, a short clean summary and a date ever come out.</summary>
public sealed class FeedParserTests
{
    private const string Rss = """
        <?xml version="1.0"?><rss version="2.0"><channel><title>Tech</title>
        <item><title>New chip &amp;amp; board launched</title><link>https://news.example.com/a</link>
          <description>&lt;p&gt;The maker announced a faster chip for phones and laptops. Details at https://evil.example/x &lt;b&gt;today&lt;/b&gt;.&lt;/p&gt;</description>
          <pubDate>Mon, 23 Nov 2026 09:00:00 GMT</pubDate></item>
        <item><title>Aggregator story</title><link>https://other.example.com/b</link>
          <description>&lt;p&gt;Article URL: https://other.example.com/b&lt;/p&gt;&lt;p&gt;Comments URL: https://news.ycombinator.com/item?id=1&lt;/p&gt;&lt;p&gt;Points: 120&lt;/p&gt;</description></item>
        <item><title>Script link</title><link>javascript:alert(1)</link></item>
        <item><title></title><link>https://news.example.com/no-title</link></item>
        <item><title>No link</title></item>
        </channel></rss>
        """;

    [Fact]
    public void Rss_gives_clean_headlines_short_text_without_markup_or_addresses_and_skips_unusable_items()
    {
        var items = FeedParser.Parse(Rss);
        Assert.Equal(2, items.Count);
        Assert.Equal("New chip & board launched", items[0].Title);
        Assert.Equal("https://news.example.com/a", items[0].Url);
        Assert.DoesNotContain("<", items[0].Summary);
        Assert.DoesNotContain("http", items[0].Summary);
        Assert.Contains("faster chip", items[0].Summary);
        Assert.Equal(new DateTimeOffset(2026, 11, 23, 9, 0, 0, TimeSpan.Zero), items[0].Published);
        Assert.Null(items[1].Summary);                        // a link aggregator's "Comments URL / Points" is not a summary
        Assert.Null(items[1].Published);
    }

    [Fact]
    public void Atom_uses_the_alternate_link_and_the_published_date()
    {
        const string atom = """
            <feed xmlns="http://www.w3.org/2005/Atom"><entry><title>Atom story</title>
              <link rel="self" href="https://feed.example.com/self"/><link rel="alternate" href="https://blog.example.com/post"/>
              <summary>A plain summary that is long enough to be kept as the text of this story.</summary><published>2026-11-24T10:30:00Z</published></entry></feed>
            """;
        var e = Assert.Single(FeedParser.Parse(atom));
        Assert.Equal("https://blog.example.com/post", e.Url);
        Assert.Equal(new DateTimeOffset(2026, 11, 24, 10, 30, 0, TimeSpan.Zero), e.Published);
        Assert.StartsWith("A plain summary", e.Summary);
    }

    [Fact]
    public void Text_is_cut_to_size_and_control_characters_are_removed()
    {
        var feed = $"<rss><channel><item><title>{new string('a', 500)}</title><link>https://x.example.com/1</link><description>{new string('b', 900)}</description></item></channel></rss>";
        var e = Assert.Single(FeedParser.Parse(feed));
        Assert.True(e.Title.Length <= FeedParser.MaxTitle); Assert.True(e.Summary!.Length <= FeedParser.MaxSummary);
        Assert.Equal("one two", FeedParser.Clean("one\u0000​ two", 50));
    }

    [Fact]
    public void Anything_that_is_not_a_feed_or_tries_entity_tricks_is_refused()
    {
        Assert.Throws<FeedFetchException>(() => FeedParser.Parse("<html><body>hello</body></html>"));
        Assert.Throws<FeedFetchException>(() => FeedParser.Parse("not xml at all"));
        Assert.Throws<FeedFetchException>(() => FeedParser.Parse("""<?xml version="1.0"?><!DOCTYPE rss [<!ENTITY x SYSTEM "file:///etc/passwd">]><rss><channel><item><title>&x;</title><link>https://a.example.com</link></item></channel></rss>"""));
    }

    [Fact]
    public void A_saved_article_becomes_a_dated_fact_that_names_its_publisher_and_carries_its_link()
    {
        var text = NewsFacts.Text(new NewsItem { Publisher = "TechCrunch", Title = "A new phone", Url = "https://tc.example.com/p", Summary = "It is fast.", PublishedAt = new DateTimeOffset(2026, 11, 23, 9, 0, 0, TimeSpan.Zero) });
        Assert.StartsWith("[NEWS from TechCrunch, published 23 Nov 2026]", text);
        Assert.Contains("\"A new phone\"", text); Assert.Contains("It is fast.", text); Assert.EndsWith("Source link: https://tc.example.com/p", text);
    }
}
