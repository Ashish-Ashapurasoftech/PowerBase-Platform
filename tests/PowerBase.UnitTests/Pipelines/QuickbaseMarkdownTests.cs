using FluentAssertions;
using PowerBase.Application.Pipelines.Outlook;
using Xunit;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>
/// Quickbase renders an Outlook Body (HTML-format field) with Markdown. Every case here is a value mapped in a live Quickbase
/// Create a Calendar Event step and the body Quickbase sent (activity target_mapping_options, 2026-12-07).
/// </summary>
public class QuickbaseMarkdownTests
{
    [Theory]
    [InlineData("Plain single", "<p>Plain single</p>")]
    [InlineData("Plain body line one\nline two", "<p>Plain body line one\nline two</p>")]
    [InlineData("<b>Bold</b> inline", "<p><b>Bold</b> inline</p>")]
    [InlineData("line1\n\nline2", "<p>line1</p>\n<p>line2</p>")]
    [InlineData("a < b & c", "<p>a &lt; b &amp; c</p>")]
    [InlineData("<div>Div body</div>", "<div>Div body</div>")]
    [InlineData("<p>Agenda line 1</p><p>Line 2</p>", "<p>Agenda line 1</p>\n<p>Line 2</p>")]
    [InlineData("**bold** and *em* and `code` and [link](http://x.com)",
        "<p><strong>bold</strong> and <em>em</em> and <code>code</code> and <a href=\"http://x.com\">link</a></p>")]
    [InlineData("# Head\n- item one\n- item two\n\n1. first\n2. second",
        "<h1>Head</h1>\n<ul>\n<li>item one</li>\n<li>\n<p>item two</p>\n</li>\n<li>\n<p>first</p>\n</li>\n<li>second</li>\n</ul>")]
    [InlineData("line  \nnext <span>s</span>\n> quote\n\n    indented code",
        "<p>line<br>\nnext <span>s</span></p>\n<blockquote>\n<p>quote</p>\n</blockquote>\n<pre><code>indented code\n</code></pre>")]
    [InlineData("<p>A</p><p>B</p>\n\nafter html\n<br>tail", "<p>A</p>\n<p>B</p>\n\n<p>after html\n<br>tail</p>")]
    [InlineData("<p>Dear Kuldip,</p><p>Thanks</p>\r\n<p>Kind regards,<br>Meet</p>", "<p>Dear Kuldip,</p>\n<p>Thanks</p>\n<p>Kind regards,<br>Meet</p>")]
    [InlineData("text\n<div>x</div>", "<p>text</p>\n<div>x</div>")]
    [InlineData("<div>x</div> tail\nmore", "<div>x</div>\n<p>tail\nmore</p>")]
    [InlineData("- a\n    - b\n- c", "<ul>\n<li>a<ul>\n<li>b</li>\n</ul>\n</li>\n<li>c</li>\n</ul>")]
    [InlineData("Title\n=====\n\n---\n\nsnake_case_word and __strong__ and _em_",
        "<h1>Title</h1>\n<hr>\n<p>snake_case_word and <strong>strong</strong> and <em>em</em></p>")]
    [InlineData("[ref link][r1]\n\n[r1]: http://r.com \"T\"\n\n![img](http://i.png \"t\") <http://auto.com> <me@x.com> &copy; \\*not em\\*",
        "<p><a href=\"http://r.com\" title=\"T\">ref link</a></p>\n<p><img alt=\"img\" src=\"http://i.png\" title=\"t\"> <a href=\"http://auto.com\">http://auto.com</a> "
        + "<a href=\"&#109;&#97;&#105;&#108;&#116;&#111;&#58;&#109;&#101;&#64;&#120;&#46;&#99;&#111;&#109;\">&#109;&#101;&#64;&#120;&#46;&#99;&#111;&#109;</a> &copy; *not em*</p>")]
    public void ToHtml_RendersLikeQuickbase(string source, string expected) =>
        QuickbaseMarkdown.ToHtml(source).Should().Be(expected);

    [Theory]
    [InlineData("")]
    [InlineData("   \n ")]
    [InlineData(null)]
    public void ToHtml_BlankIsEmpty(string? source) => QuickbaseMarkdown.ToHtml(source).Should().Be("");
}
