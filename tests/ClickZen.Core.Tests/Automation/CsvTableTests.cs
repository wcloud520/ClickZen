using ClickZen.Core.Automation;

namespace ClickZen.Core.Tests.Automation;

public sealed class CsvTableTests
{
    [Fact]
    public void Parse_handles_bom_headers_quotes_embedded_newlines_and_crlf()
    {
        var csv = "\uFEFFusername,password,game_region\r\n" +
                  "\"a,b\",\"p\"\"q\",\"line1\nline2\"\r\n" +
                  "user2,pass2,NA\r\n\r\n";

        var rows = CsvTable.Parse(csv);

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "username", "password", "game_region" }, rows[0]);
        Assert.Equal(new[] { "a,b", "p\"q", "line1\nline2" }, rows[1]);
        Assert.Equal(new[] { "user2", "pass2", "NA" }, rows[2]);
    }

    [Fact]
    public void Parse_returns_empty_for_blank_input()
    {
        Assert.Empty(CsvTable.Parse(""));
        Assert.Empty(CsvTable.Parse(null));
    }
}
