using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

public sealed class SongMemoryStore
{
    private readonly SongPreloader _songPreloader;
    private readonly string _assetRoot;

    public SongMemoryStore(SongPreloader songPreloader, string assetRoot)
    {
        _songPreloader = songPreloader;
        _assetRoot = assetRoot;
        CurrentLibrary = new SongLibrary([]);
    }

    public event EventHandler? SongsChanged;

    public SongLibrary CurrentLibrary { get; private set; }

    public async Task InitializeAsync(IProgress<SongPreloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        CurrentLibrary = await _songPreloader.LoadIntoMemoryAsync(_assetRoot, progress, cancellationToken);
        SongsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task ReloadAsync(IProgress<SongPreloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        CurrentLibrary = await _songPreloader.LoadIntoMemoryAsync(_assetRoot, progress, cancellationToken);
        SongsChanged?.Invoke(this, EventArgs.Empty);
    }
}
