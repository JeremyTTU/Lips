using LipsClone.Game.Engine;
using LipsClone.Game.Models;
using LipsClone.Game.Presentation;
using LipsClone.Game.Services;

var assetRoot = Path.Combine(AppContext.BaseDirectory, "Assets", "Songs");
var songLibrary = new SongLibrary(SongCatalog.CreateStarterSongs(assetRoot));
var scoringService = new ScoringService();
var inputSource = new SimulatedSingerInputSource();

var game = new KaraokeGame(songLibrary, scoringService, inputSource);
var consoleView = new ConsoleGameView(game);

Console.WriteLine("Lips-inspired Karaoke Prototype");
Console.Write("Enter player name: ");

var playerName = Console.ReadLine();
if (string.IsNullOrWhiteSpace(playerName))
{
    playerName = "Player One";
}

var player = new Player(playerName);

Console.WriteLine();
Console.WriteLine("Available songs:");

for (var i = 0; i < songLibrary.Songs.Count; i++)
{
    var song = songLibrary.Songs[i];
    Console.WriteLine($"{i + 1}. {song.Title} - {song.Artist}");
}

Console.Write("Pick a song number: ");
var selectionRaw = Console.ReadLine();
var selection = int.TryParse(selectionRaw, out var parsedSelection) ? parsedSelection : 1;

var chosenSong = songLibrary.GetByIndex(selection - 1) ?? songLibrary.Songs[0];

Console.WriteLine();
Console.WriteLine("Press ENTER to start singing...");
Console.ReadLine();

game.StartSession(player, chosenSong);

Console.WriteLine();
Console.WriteLine("Press ENTER to exit.");
Console.ReadLine();
