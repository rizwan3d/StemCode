using FluentAssertions;
using StemCode.Infrastructure.Tools;

namespace StemCode.Tests.Infrastructure.Tools;

public sealed class ComputerClipboardTests
{
    [Fact]
    public void AcceptsBoundedPlainTextAndLineBreaks()
    {
        const string value = "Hello\n世界\t!";
        ComputerClipboard.Validate(value).Should().Be(value);
    }

    [Fact]
    public void RejectsOversizedControlAndRichTextContent()
    {
        Action oversized = () => ComputerClipboard.Validate(new string('a', 4097));
        oversized.Should().Throw<ArgumentException>();
        Action binary = () => ComputerClipboard.Validate("hello\0world");
        binary.Should().Throw<ArgumentException>();
        Action rich = () => ComputerClipboard.Validate("{\\rtf1 sample}");
        rich.Should().Throw<ArgumentException>();
    }
}
