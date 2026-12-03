using API;
using System.Text;

namespace Tests;

public class FileNameTests
{
    [Theory]
    [InlineData("Kore ga Watashi no Goshujin-sama ()", "Kore ga Watashi no Goshujin-sama")]
    [InlineData("Title [] - Ch.7", "Title - Ch.7")]
    [InlineData("Title (2020)", "Title (2020)")]
    [InlineData("A  ( )  B", "A B")]
    public void RemovesEmptyBrackets(string name, string expected) => Assert.Equal(expected, name.RemoveEmptyBrackets());

    [Fact]
    public void LongChapterName_IsShortenedAndKeepsTheExtension()
    {
        string name = "Kore ga Watashi no Goshujin-sama - Vol.2 Ch.7 - Chise Izumi Lum Misuzu Korona Iyo Feldinan Gin Rei Misa Kasumi " +
                      "Hirosure Pai Kana-san Shia Dakki Shampoo Kanata Dama Chiyoko Rikuni Noriko Nadia Asuka Tsubasa Mamimi Arumi Minmer " +
                      "Sharon Yoshino Silky Julia Twinkle";
        string fitted = name.FitFileName(".cbz");
        Assert.True(Encoding.UTF8.GetByteCount(fitted) <= 240);
        Assert.EndsWith(".cbz", fitted);
        Assert.StartsWith("Kore ga Watashi no Goshujin-sama - Vol.2 Ch.7 - Chise", fitted);
        Assert.DoesNotContain(" .cbz", fitted);
    }

    [Fact]
    public void ShortNames_AreUnchanged() => Assert.Equal("Blue Lock - Ch.1.cbz", "Blue Lock - Ch.1".FitFileName(".cbz"));

    [Fact]
    public void MultiByteCharacters_AreNotCutInHalf()
    {
        string fitted = new string('é', 300).FitFileName(".cbz");
        Assert.True(Encoding.UTF8.GetByteCount(fitted) <= 240);
        Assert.Equal(118, fitted.Length - 4); // 2 bytes each: (240 - 4) / 2
    }

    private static API.Schema.MangaContext.Manga Series(string name, uint? year) =>
        new(name, "", "", API.Schema.MangaContext.MangaReleaseStatus.Continuing, [], [], [], [], year: year);

    [Fact]
    public void FolderName_KeepsTheYear_AndDropsEmptyBrackets()
    {
        Assert.Equal("Blue Lock (2018)", API.Naming.NamingFormatter.SeriesFolderName("%M (%Y)", Series("Blue Lock", 2018)));
        Assert.Equal("Kore ga Watashi no Goshujin-sama", API.Naming.NamingFormatter.SeriesFolderName("%M (%Y)", Series("Kore ga Watashi no Goshujin-sama", null)));
        Assert.Equal("Blue Lock", API.Naming.NamingFormatter.SeriesFolderName("%M (%Y)", Series("Blue Lock", 2018), withoutYear: true));
    }
}
