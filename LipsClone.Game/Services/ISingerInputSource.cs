using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

public interface ISingerInputSource
{
    SingingSample CaptureSample(Player player, Song song, PitchWindow pitchWindow);
}
