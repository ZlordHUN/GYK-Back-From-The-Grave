using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    public static partial class DebugChatCommands
    {
        private static void ExecuteHelpCommand(
            List<string> args,
            Action<string> respond)
        {
            string subcommand = args.Count > 1
                ? NormalizeCommand(args[1])
                : string.Empty;

            if (subcommand == "lobbyid")
            {
                respond("/lobbyid — host: show and copy the current lobby code for Join Game > Join by Code");
                respond("Works without friend presence. Private lobbies still require a Steam invitation.");
            }
            else if (subcommand == "time")
            {
                respond("/time set <time> — set time (e.g. 12:00, 0.5)");
                respond("/time set <day> <time> — set day and time");
                respond("/time status — show current day/time");
            }
            else if (subcommand == "weather")
            {
                respond("/weather set preset <name> — set weather preset");
                respond("/weather set rain|fog|wind <0-5> — override weather value");
                respond("/weather clear — clear all forced weather");
                respond("/weather reset — reset to daily defaults");
            }
            else if (subcommand == "give")
            {
                respond("/give <item_name|item_id> [amount] — give item to yourself");
                respond("/give <player> <item_name|item_id> [amount] — give item to player");
                respond("Use a unique player name or character ID; use steam:<id> " +
                        "to disambiguate or to target a name that is also an item alias.");
                respond("/give money <bronze> — add to your personal balance");
                respond("/give energy <signed amount> — change your personal energy");
                respond("/give beer [amount] — give yourself bronze beer");
                respond("Item suggestions use localized names and distinguish " +
                        "bronze, silver, and gold variants.");
                respond("Examples: /give beer, /give energy -25, " +
                        "/give PlayerName gold_beer 5, /give steam:7656119... gold_beer");
            }
            else if (subcommand == "kill")
            {
                respond("/kill — kill yourself");
                respond("/kill <player> — kill that player");
                respond("Each player is killed by their own client, so a kill " +
                        "you do not own is authorized by the host first. A name " +
                        "that matches more than one player is refused.");
                respond("Use steam:<id> when the player's name is ambiguous.");
            }
            else if (subcommand == "morguecount")
            {
                string[] lines = MorgueCountCommandSyntax.GetHelpLines();
                for (int i = 0; i < lines.Length; i++)
                    respond(lines[i]);
            }
            else if (subcommand == "retention")
            {
                respond("/retention — host-only read-only checkpoint retention review");
                respond("/retention prune-empty — host-only explicit cleanup of old empty pending-grant directories");
                respond("Shows each selected campaign's retention floor, pinned " +
                        "dependencies and revalidation status, then each published " +
                        "revision's required remote peers as pending, acknowledged or " +
                        "failed, then any returning-character shadow decisions logged " +
                        "at host start or a running join. Bare /retention never deletes. " +
                        "prune-empty removes no grant records or checkpoint containers.");
            }
            else if (subcommand == "checkpoint" && IsCheckpointCommandAvailable())
            {
                respond("/checkpoint — host-only: save one campaign checkpoint of a solo host (testing)");
                respond("Needs the [Debug] EnableHostCheckpoint setting and no other player admitted. " +
                        "It prints accepted, busy, rejected or failed with the reason. " +
                        "Manual saves and autosaves are refused while a checkpoint runs or is unfinished.");
            }
            else if (subcommand == "spawn")
            {
                respond("/spawn corpse [amount] — spawn complete corpses near you");
                respond($"Amount is limited to {MaxCorpseSpawnCount}.");
            }
            else if (subcommand == "test")
            {
                respond("/test zone-recovery — client: drop the next host zone event " +
                        "and immediate snapshot to verify periodic map recovery");
            }
            else if (subcommand == "tp")
            {
                respond("/tp <player> — teleport yourself to that player");
                respond("Use a unique name or character ID, or steam:<id> to disambiguate.");
            }
            else
            {
                respond("/help [command] — show command help\n" +
                        "/lobbyid — show and copy your hosted lobby code (no cheats required)\n" +
                        "/time — set or view time of day\n" +
                        "/weather — set weather, rain, fog, wind\n" +
                        "/give — give items to yourself or others\n" +
                        "/kill — kill yourself or another player\n" +
                        "/morguecount — inspect or explicitly repair the shared morgue count\n" +
                        "/retention — host-only read-only checkpoint retention review\n" +
                        "/retention prune-empty — explicitly remove old empty grant directories\n" +
                        (IsCheckpointCommandAvailable()
                            ? "/checkpoint — host-only: save one campaign checkpoint (testing)\n"
                            : string.Empty) +
                        "/spawn — spawn world objects near you\n" +
                        "/test — run a controlled multiplayer recovery test\n" +
                        "/tp — teleport yourself to another player\n" +
                        "Use /help <command> for details. Cheats can be " +
                        "enabled in Multiplayer Settings.");
            }
        }
    }
}
