using LipsClone.Game.Models;
using LipsClone.Game.Services;

namespace LipsClone.Game.Engine;

public sealed class KaraokeGame
{
    private readonly SongLibrary _songLibrary;
    private readonly ScoringService _scoringService;
    private readonly ISingerInputSource _inputSource;

    public KaraokeGame(SongLibrary songLibrary, ScoringService scoringService, ISingerInputSource inputSource)
    {
        _songLibrary = songLibrary;
        _scoringService = scoringService;
        _inputSource = inputSource;
    }

    public event EventHandler<SongSelectedEventArgs>? SongSelected;
    public event EventHandler<SessionStartedEventArgs>? SessionStarted;
    public event EventHandler<PhraseStartedEventArgs>? PhraseStarted;
    public event EventHandler<NoteJudgedEventArgs>? NoteJudged;
    public event EventHandler<ScoreChangedEventArgs>? ScoreChanged;
    public event EventHandler<SessionEndedEventArgs>? SessionEnded;

    public IReadOnlyList<Song> Songs => _songLibrary.Songs;

    public void StartSession(Player player, Song song)
    {
        SongSelected?.Invoke(this, new SongSelectedEventArgs(song));

        var performance = new PerformanceState();
        var judgements = new List<NoteJudgement>();

        SessionStarted?.Invoke(this, new SessionStartedEventArgs(player, song));

        foreach (var phrase in song.PitchWindows)
        {
            PhraseStarted?.Invoke(this, new PhraseStartedEventArgs(song, phrase));

            var sample = _inputSource.CaptureSample(player, song, phrase);
            var judgement = _scoringService.Judge(phrase, sample, performance.CurrentStreak);

            judgements.Add(judgement);
            performance.ApplyJudgement(judgement);

            NoteJudged?.Invoke(this, new NoteJudgedEventArgs(judgement));
            ScoreChanged?.Invoke(this, new ScoreChangedEventArgs(player, performance.Score, performance.CurrentStreak, performance.BestStreak));
        }

        var result = new SessionResult(player, song, performance.Score, performance.BestStreak, judgements);
        SessionEnded?.Invoke(this, new SessionEndedEventArgs(result));
    }
}
