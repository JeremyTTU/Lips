using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

public sealed class SongLibrary
{
    public SongLibrary(IReadOnlyList<Song> songs)
    {
        Songs = songs;
    }

    public IReadOnlyList<Song> Songs { get; }

    public Song? GetByIndex(int index)
    {
        if (index < 0 || index >= Songs.Count)
        {
            return null;
        }

        return Songs[index];
    }
}
