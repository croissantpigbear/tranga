using System.Text;
using API.LuaModules;
using NLua;

namespace Tests;

public class LuaBytesTests
{
    [Fact]
    public void BinaryBody_ReachesLuaByteForByte()
    {
        // Hitomi's index-all.nozomi: gallery numbers as 32-bit big-endian integers
        byte[] data = [0x00, 0x00, 0x30, 0x39, 0xFF, 0x80, 0x01, 0x02];
        using Lua lua = new();
        lua.State.Encoding = LuaText.StateEncoding;
        lua["s"] = LuaText.FromBytes(data);
        object[] r = lua.DoString("return s:len(), s:byte(1) * 16777216 + s:byte(2) * 65536 + s:byte(3) * 256 + s:byte(4), s:byte(5)");
        Assert.Equal(8L, Convert.ToInt64(r[0]));
        Assert.Equal(12345L, Convert.ToInt64(r[1]));
        Assert.Equal(255L, Convert.ToInt64(r[2]));
    }

    [Fact]
    public void Utf8Text_IsTheSameAsBefore()
    {
        const string text = "<title>彼女、お借りします</title>";
        Assert.Equal(LuaText.ToLua(text), LuaText.FromBytes(Encoding.UTF8.GetBytes(text)));
    }
}
