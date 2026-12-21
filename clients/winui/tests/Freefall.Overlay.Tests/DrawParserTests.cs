using Freefall.Overlay.Marks;

namespace Freefall.Overlay.Tests;

public sealed class DrawParserTests
{
    static DrawSpec Draw(string line, int? w = 1280, int? h = 800)
    {
        var r = DrawParser.Parse(line, w, h);
        Assert.True(r.Ok, $"{line}: {r.Error}");
        return Assert.IsType<DrawLine>(r.Line).Spec;
    }

    static string Bad(string line, int? w = 1280, int? h = 800)
    {
        var r = DrawParser.Parse(line, w, h);
        Assert.False(r.Ok, $"{line} parsed");
        return r.Error!;
    }

    [Fact]
    public void Box_with_label_and_options()
    {
        var s = Draw("box 10 20 300 40 \"Save\" @save keep color=red width=5");
        Assert.Equal(DrawShape.Box, s.Shape);
        Assert.Equal([10, 20, 300, 40], s.Nums);
        Assert.Equal("Save", s.Text);
        Assert.Equal("save", s.Id);
        Assert.True(s.Keep);
        Assert.Equal("red", s.Color);
        Assert.Equal(5, s.Width);
    }

    [Theory]
    [InlineData("rect 1 2 3 4", "Box")]
    [InlineData("rectangle 1 2 3 4", "Box")]
    [InlineData("oval 1 2 3 4", "Ellipse")]
    [InlineData("polyline 1 2 3 4", "Stroke")]
    [InlineData("highlighter 1 2 3 4", "Marker")]
    [InlineData("badge 3 1 2", "Step")]
    [InlineData("eraser @a", "Erase")]
    [InlineData("callout 1 2 \"hi\"", "Card")]
    [InlineData("highlight 1 2 3 4", "Highlight")]
    [InlineData("Box 1 2 3 4", "Box")]
    [InlineData("ink circle 5 5 3", "Circle")]
    public void Aliases_and_case(string line, string shape) => Assert.Equal(Enum.Parse<DrawShape>(shape), Draw(line).Shape);

    [Fact]
    public void Every_form_parses()
    {
        Assert.Equal([100, 100, 30], Draw("circle 100 100 30 \"here\"").Nums);
        Assert.Equal(7, Draw("circle #7").Element);
        Assert.Equal(3, Draw("ellipse #3 \"x\"").Element);
        Assert.Equal([1, 2, 30, 40], Draw("line 1 2 30 40").Nums);
        var arrow = Draw("arrow 10 10 200 200 \"go\" straight");
        Assert.True(arrow.Straight);
        Assert.Equal("go", arrow.Text);
        Assert.Equal(12, Draw("arrow #12 \"Save\"").Element);
        Assert.Equal(6, Draw("stroke 1 1 2 2 3 3").Nums.Count);
        var step = Draw("step 3 50 60 \"Open\"");
        Assert.Equal(3, step.Step);
        Assert.Equal([50, 60], step.Nums);
        var stepEl = Draw("step 2 #9 \"Pick\"");
        Assert.Equal(2, stepEl.Step);
        Assert.Equal(9, stepEl.Element);
        Assert.Equal("Name", Draw("label 5 5 \"Name\"").Text);
        Assert.Equal(4, Draw("label #4 \"Name\"").Element);
        Assert.Equal("a\nb", Draw("card 5 5 \"a\\nb\"").Text);
        Assert.Equal(2, Draw("card #2 \"note\"").Element);
        Assert.Equal("Hi", Draw("text 5 5 \"Hi\"").Text);
        Assert.Equal([10, 10, 5, 5, -3, 4], Draw("pen 10 10 5 5 -3 4").Nums);
        Assert.Equal(DrawShape.Marker, Draw("marker 10 10 50 0").Shape);
        Assert.Equal("old", Draw("erase @old").Id);
        Assert.Equal([1, 2, 3, 4], Draw("erase 1 2 3 4").Nums);
        Assert.Equal("**Yes**", Draw("answer \"**Yes**\"").Text);
        Assert.Equal(5, Draw("answer #5 \"There\"").Element);
        Assert.Equal([40, 50], Draw("answer 40 50 \"There\"").Nums);
    }

    [Fact]
    public void Answer_takes_a_colon_or_plain_words()
    {
        Assert.Equal("Done", Draw("answer: \"Done\"").Text);
        Assert.Equal("The menu is at the top", Draw("answer The menu is at the top").Text);
        Assert.Equal("say \"hi\"", Draw("answer: say \"hi\"").Text);
        Assert.Contains("longer than 4000", Bad("answer \"" + new string('a', 4001) + "\""), StringComparison.Ordinal);
    }

    [Fact]
    public void Clear_and_point()
    {
        Assert.IsType<ClearLine>(DrawParser.Parse("clear").Line);
        Bad("clear everything");
        var p = Assert.IsType<PointLine>(DrawParser.Parse("point 100 200 \"Save\"", 1280, 800).Line);
        Assert.Equal((100, 200, "Save"), (p.X, p.Y, p.Label));
        Assert.Null(p.Element);
        var q = Assert.IsType<PointLine>(DrawParser.Parse("point 1, 2").Line);
        Assert.Equal("", q.Label);
        var e = Assert.IsType<PointLine>(DrawParser.Parse("point #12 'Send'").Line);
        Assert.Equal(12, e.Element);
        Assert.Equal("Send", e.Label);
        Assert.Contains("outside screenshot", Bad("point 2000 10"), StringComparison.Ordinal);
        Assert.Contains("optional quoted label", Bad("point 10 10 Save"), StringComparison.Ordinal);
        Assert.Contains("needs X Y", Bad("point here"), StringComparison.Ordinal);
        Assert.Contains("no element #0", Bad("point #0"), StringComparison.Ordinal);
    }

    [Fact]
    public void Options_colours_and_ids()
    {
        Assert.Equal("blue", Draw("circle 5 5 3 blue").Color);
        Assert.Equal("teal", Draw("circle 5 5 3 colour=Teal").Color);
        Assert.Equal("#ff0000", Draw("circle 5 5 3 color=#FF0000").Color);
        Assert.Equal("#ff000080", Draw("circle 5 5 3 color=#FF000080").Color);
        Assert.Contains("nearly invisible", Bad("circle 5 5 3 color=#FF000010"), StringComparison.Ordinal);
        Assert.Contains("unknown color", Bad("circle 5 5 3 color=chartreuse"), StringComparison.Ordinal);
        Assert.Equal("my_id-2", Draw("circle 5 5 3 id=my_id-2").Id);
        Assert.Contains("bad id", Bad("circle 5 5 3 @" + new string('a', 25)), StringComparison.Ordinal);
        Assert.Contains("bad id", Bad("circle 5 5 3 @no.dots"), StringComparison.Ordinal);
        Assert.Equal(24, Draw("line 1 1 9 9 width=24").Width);
        Assert.Contains("width must be 1-24", Bad("line 1 1 9 9 width=0"), StringComparison.Ordinal);
        Assert.Contains("unknown label option", Bad("label 1 1 \"x\" width=3"), StringComparison.Ordinal);
        Assert.Equal(300, Draw("pen 1 1 2 2 speed=slow").Speed);
        Assert.Equal(1600, Draw("stroke 1 1 2 2 speed=fast").Speed);
        Assert.Equal(200, Draw("marker 1 1 2 2 speed=200").Speed);
        Assert.Contains("speed must be", Bad("pen 1 1 2 2 speed=10"), StringComparison.Ordinal);
        Assert.Contains("unknown box option", Bad("box 1 1 2 2 speed=fast"), StringComparison.Ordinal);
        Assert.Equal("star.fill", Draw("label 1 1 \"x\" icon=star.fill").Icon);
        Assert.Contains("not allowed", Bad("label 1 1 \"x\" icon=apple.logo"), StringComparison.Ordinal);
        Assert.Contains("unknown box option", Bad("box 1 1 2 2 icon=star"), StringComparison.Ordinal);
        Assert.Contains("unknown line option", Bad("line 1 1 9 9 straight"), StringComparison.Ordinal);
    }

    [Fact]
    public void Quoting_escapes_and_separators()
    {
        Assert.Equal("say \"hi\" \\ there", Draw("label 1 1 \"say \\\"hi\\\" \\\\ there\"").Text);
        Assert.Equal("it's", Draw("label 1 1 'it\\'s'").Text);
        Assert.Equal("a b", Draw("label 1 1 \"a\\nb\"").Text);
        Assert.Equal([10, 20, 30, 40], Draw("box 10,20,30,40").Nums);
        Assert.Equal("Save", Draw("box 1 2 3 4 \u201CSave\u201D").Text);
        Assert.Equal(DrawShape.Box, Draw("- box 1 2 3 4").Shape);
        Assert.Equal([1, 2, 3, 4], Draw("box(1, 2, 3, 4)").Nums);
        Assert.Contains("unterminated", Bad("label 1 1 \"open"), StringComparison.Ordinal);
        Assert.Equal(@"C:\path", DrawParser.Unquote(@"""C:\path"""));
    }

    [Fact]
    public void Numbers_round_half_to_even()
    {
        Assert.Equal([10, 20, 30, 40], Draw("box 10.5 20 30 40").Nums);
        Assert.Equal([12, 20, 30, 40], Draw("box 11.5 20 30 40").Nums);
        Assert.Null(DrawParser.Number("1e3"));
        Assert.Null(DrawParser.Number("99999999999"));
    }

    [Fact]
    public void Limits_and_bounds()
    {
        Assert.Contains("runs outside screenshot", Bad("box 1200 10 100 10"), StringComparison.Ordinal);
        Assert.Contains("corner", Bad("box -1 10 10 10"), StringComparison.Ordinal);
        Assert.Contains("positive W H", Bad("box 1 1 0 10"), StringComparison.Ordinal);
        Assert.Contains("positive R", Bad("circle 10 10 0"), StringComparison.Ordinal);
        Assert.Contains("larger than the screenshot", Bad("circle 10 10 2000"), StringComparison.Ordinal);
        Assert.Contains("two different points", Bad("line 5 5 5 5"), StringComparison.Ordinal);
        Assert.Contains("takes coordinates, not #N", Bad("line #3"), StringComparison.Ordinal);
        Assert.Contains("step number must be 1-99", Bad("step 100 1 1"), StringComparison.Ordinal);
        Assert.Contains("step number must be 1-99", Bad("step 0 1 1"), StringComparison.Ordinal);
        Assert.Contains("stroke needs 2-48 points", Bad("stroke 1 1"), StringComparison.Ordinal);
        Assert.Contains("stroke needs 2-48 points", Bad("stroke 1 1 2"), StringComparison.Ordinal);
        Assert.True(DrawParser.Parse("stroke " + string.Join(' ', Enumerable.Repeat("1 1", 48)), 1280, 800).Ok);
        Bad("stroke " + string.Join(' ', Enumerable.Repeat("1 1", 49)));
        Assert.Contains("1-64 moves", Bad("pen 1 1"), StringComparison.Ordinal);
        Assert.True(DrawParser.Parse("pen 1 1 " + string.Join(' ', Enumerable.Repeat("1 1", 64)), 1280, 800).Ok);
        Bad("pen 1 1 " + string.Join(' ', Enumerable.Repeat("1 1", 65)));
        Assert.Contains("runs outside screenshot", Bad("pen 10 10 -20 0"), StringComparison.Ordinal);
        Assert.Contains("label text must be 1-120", Bad("label 1 1 \"" + new string('x', 121) + "\""), StringComparison.Ordinal);
        Assert.Contains("longer than 600", Bad("card 1 1 \"" + new string('x', 601) + "\""), StringComparison.Ordinal);
        Assert.Contains("label needs", Bad("label 1 1"), StringComparison.Ordinal);
        Assert.Contains("erase needs", Bad("erase"), StringComparison.Ordinal);
        Assert.Contains("erase needs", Bad("erase @a keep"), StringComparison.Ordinal);
        Assert.Contains("erase needs", Bad("erase 1 2 3 4 @a"), StringComparison.Ordinal);
        Assert.Contains("no element #0", Bad("box #0"), StringComparison.Ordinal);
        Assert.Contains("takes no text", Bad("line 1 1 5 5 \"x\""), StringComparison.Ordinal);
        Assert.Contains("control characters", Bad("card 1 1 \"a\u0007b\""), StringComparison.Ordinal);
        // Without a frame size only negative points are refused.
        Assert.True(DrawParser.Parse("box 5000 5000 10 10", null, null).Ok);
    }

    [Fact]
    public void Refuses_secret_asks_and_strips_links()
    {
        Assert.Contains("asks for a password", Bad("label 1 1 \"Enter your password here\""), StringComparison.Ordinal);
        Assert.Contains("asks for a password", Bad("card 1 1 \"Please type the verification code\""), StringComparison.Ordinal);
        Assert.Equal("Password field", Draw("label 1 1 \"Password field\"").Text);
        Assert.Equal("See Docs and https://x.y/z", Draw("card 1 1 \"See [Docs](https://a.b) and <https://x.y/z>\"").Text);
    }

    [Theory]
    [InlineData("click 10 20")]
    [InlineData("box10 1 2 3")]
    [InlineData("")]
    [InlineData("frobnicate 1 2")]
    public void Not_a_draw_line(string line) => Bad(line);
}
