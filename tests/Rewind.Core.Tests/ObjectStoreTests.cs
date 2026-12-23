using System.Security.Cryptography;
using Rewind.Core.Storage;

namespace Rewind.Core.Tests;

public sealed class ObjectStoreTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly ObjectStore _store;

    public ObjectStoreTests() => _store = new ObjectStore(_temp.Folder("objects"));

    public void Dispose() => _temp.Dispose();

    private string FileOf(string hash) => Path.Combine(_temp.Path, "objects", hash[..2], hash);

    [Fact]
    public void Put_then_Get_returns_same_bytes()
    {
        var bytes = "some settings"u8.ToArray();
        var hash = _store.Put(bytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), hash);
        Assert.Equal(bytes, _store.Get(hash));
    }

    [Fact]
    public void Empty_piece_round_trips() => Assert.Empty(_store.Get(_store.Put([])));

    [Fact]
    public void Put_same_bytes_twice_stores_one_file()
    {
        _store.Put("same"u8);
        _store.Put("same"u8);
        Assert.Single(_store.List());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Get_throws_when_a_stored_byte_is_flipped(bool compressible)
    {
        var bytes = compressible ? new byte[5000] : RandomNumberGenerator.GetBytes(5000);
        var hash = _store.Put(bytes);
        var stored = File.ReadAllBytes(FileOf(hash));
        stored[stored.Length / 2] ^= 0xFF;
        File.WriteAllBytes(FileOf(hash), stored);
        Assert.Equal(hash, Assert.Throws<DamagedPieceException>(() => _store.Get(hash)).Hash);
    }

    [Fact]
    public void Get_throws_when_the_piece_is_missing() =>
        Assert.Throws<DamagedPieceException>(() => _store.Get(new string('a', 64)));

    [Fact]
    public void Compressible_piece_takes_less_space()
    {
        var hash = _store.Put(new byte[100_000]);
        Assert.True(new FileInfo(FileOf(hash)).Length < 1_000);
    }

    [Fact]
    public void Incompressible_piece_is_stored_with_at_most_1_byte_overhead()
    {
        var hash = _store.Put(RandomNumberGenerator.GetBytes(100_000));
        Assert.True(new FileInfo(FileOf(hash)).Length <= 100_001);
    }

    [Fact]
    public void Oversized_piece_is_refused() =>
        Assert.Throws<ArgumentException>(() => _store.Put(new byte[ObjectStore.MaxPieceBytes + 1]));

    [Fact]
    public void List_ignores_files_whose_name_is_not_a_hash()
    {
        var hash = _store.Put("x"u8);
        _temp.File(@"objects\ab\holiday.jpg");
        _temp.File($@"objects\{hash[..2]}\{hash}.tmp");
        Assert.Equal([hash], _store.List());
    }

    [Theory]
    [InlineData(@"..\..\important")]
    [InlineData("")]
    [InlineData("ABCDEF")]
    public void Names_that_are_not_hashes_are_refused(string name)
    {
        Assert.Throws<ArgumentException>(() => _store.Get(name));
        Assert.Throws<ArgumentException>(() => _store.Delete(name));
    }

    [Fact]
    public void Delete_removes_the_piece()
    {
        var hash = _store.Put("x"u8);
        _store.Delete(hash);
        Assert.False(_store.Exists(hash));
    }
}
