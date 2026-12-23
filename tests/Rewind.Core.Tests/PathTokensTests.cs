using Rewind.Core.Paths;

namespace Rewind.Core.Tests;

public class PathTokensTests
{
    private readonly PathTokens _alex = new(@"C:\Users\alex", @"C:\ProgramData");
    private readonly PathTokens _sam = new(@"C:\Users\sam", @"C:\ProgramData");

    [Theory]
    [InlineData(@"C:\Users\alex\Documents\a.txt", @"%USERPROFILE%\Documents\a.txt")]
    [InlineData(@"c:\users\ALEX\Documents\a.txt", @"%USERPROFILE%\Documents\a.txt")]
    [InlineData(@"C:\Users\alex", "%USERPROFILE%")]
    [InlineData(@"C:\ProgramData\Foo", @"%PROGRAMDATA%\Foo")]
    [InlineData(@"C:\Users\alexk\x", @"C:\Users\alexk\x")]
    [InlineData(@"D:\Games\x", @"D:\Games\x")]
    public void ToPortable(string live, string expected) => Assert.Equal(expected, _alex.ToPortable(live));

    [Fact]
    public void Path_moves_to_a_different_user_name() =>
        Assert.Equal(@"C:\Users\sam\Documents\a.txt", _sam.ToLocal(_alex.ToPortable(@"C:\Users\alex\Documents\a.txt")));

    [Theory]
    [InlineData(@"%USERPROFILE%\..\..\Windows\x")]
    [InlineData(@"C:\Games\..\Windows\x")]
    [InlineData(@"relative\x")]
    [InlineData(@"%WINDIR%\x")]
    public void ToLocal_refuses_paths_that_escape_or_are_unknown(string portable) =>
        Assert.Throws<InvalidDataException>(() => _sam.ToLocal(portable));

    [Theory]
    [InlineData(@"C:\Users\alex\AppData\x;C:\tools", @"C:\Users\sam\AppData\x;C:\tools")]
    [InlineData(@"""c:\users\ALEX\a.exe"" %1", @"""C:\Users\sam\a.exe"" %1")]
    [InlineData(@"C:\Users\alexk\x", @"C:\Users\alexk\x")]
    [InlineData(@"C:\Users\alex", @"C:\Users\sam")]
    public void RewriteText_moves_only_the_old_profile(string text, string expected) =>
        Assert.Equal(expected, _sam.RewriteText(text, @"C:\Users\alex"));
}
