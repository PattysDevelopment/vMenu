using System.Globalization;
using System.Numerics;

using CitizenFX.FiveM.Server;
using CitizenFX.FiveM.Server.Entities;
using CitizenFX.FiveM.Shared;
using CitizenFX.FiveM.Shared.Serialization;

using vMenu.Enhanced.Configuration.Server;
using vMenu.Enhanced.Data.Crime;
using vMenu.Enhanced.Data.Permissions;
using vMenu.Enhanced.Data.PlayerState;
using vMenu.Enhanced.Data.Ticks;
using vMenu.Enhanced.Logging;
using vMenu.Enhanced.Permissions.Server;
using vMenu.Enhanced.Players.Server;
using vMenu.Enhanced.Serialization.Server;
using vMenu.Enhanced.Ticks.Server;
using vMenu.Enhanced.Webhooks.Server;

using WantedSettings = vMenu.Enhanced.Data.Configuration.Settings.Wanted;

namespace vMenu.Enhanced.Actions.Server.Handlers;

// The player driven wanted level. Everything that changes a player's heat happens here, on the server:
// clients only ever say what they saw, and every claim is checked against where the two players really
// are. Assault is read from the game's own weaponDamageEvent, which the attacker's machine raises, so the
// one who could lie about it is the one it would hurt.
public static class WantedSystem
{
    private const string DamageEvent = "weaponDamageEvent";

    private const string DroppedEvent = "playerDropped";

    private const string ClearCommand = "clearwanted";

    private const string SetCommand = "setwanted";

    private const float MaxHeat = 150f;

    // Stars from heat. Index is the star count, value the heat it starts at.
    private static readonly float[] StarThresholds = [0f, 8f, 20f, 45f, 70f, 100f];

    // Positions move between a client seeing something and the server hearing about it, so ranges get
    // this much slack on top of the configured value.
    private const float RangeSlack = 20f;

    // Damage is checked over a long range because of rifles, but not the whole map.
    private const float MaxAssaultRange = 600f;

    private const int ShotsCooldownMs = 5000;

    private const int CarjackCooldownMs = 15000;

    private const int AssaultCooldownMs = 3000;

    // A sighting this recent keeps the suspect locked: officers see them live, and their stars hold.
    private const int LockMs = 5000;

    private const int WitnessBurstAllowance = 12;

    private const int WitnessBurstWindowMs = 5000;

    private const int SightingMinimumGapMs = 750;

    private const long TickMs = 1000;

    private const int BroadcastEveryTicks = 2;

    private static readonly Dictionary<int, Heat> Heats = [];

    // Keyed by suspect * 8 + crime, or suspect * 1_000_000 + victim for assault.
    private static readonly Dictionary<long, int> Cooldowns = [];

    private static readonly PlayerWindows WitnessBursts = new();

    private static readonly Dictionary<int, int> LastSighting = [];

    private static readonly HashSet<int> PoliceShown = [];

    private static bool _registered;

    private static int _ticks;

    private static bool _wasEnabled;

    private static bool Enabled => ServerConfig.Value(WantedSettings.Enabled);

    private static string PoliceRole => ServerConfig.Value(WantedSettings.PoliceRole);

    public static void Register()
    {
        if (_registered)
        {
            return;
        }

        _registered = true;

        API.OnNetEvent(WantedEvents.ReportWitness, new Action<Player, int, int>(OnWitness), false);
        API.OnNetEvent(WantedEvents.ReportSighting, new Action<Player, string>(OnSighting), false);
        API.OnEvent(DamageEvent, new Action<MessagePackBuffer?, MessagePackBuffer?>(OnDamage), false);
        API.OnEvent(DroppedEvent, new Action<int, string?>(OnPlayerDropped), false);

        SharedAPI.Commands.RegisterCommand(ClearCommand, false, new Action<int, string>(OnClearCommand));
        SharedAPI.Commands.RegisterCommand(SetCommand, false, new Action<int, string>(OnSetCommand));

        DutyGate.Changed += OnDutyChanged;

        ServerConfig.AddEventListenerFor([WantedSettings.Enabled, WantedSettings.PoliceRole], OnSettingsChanged);

        ServerTickRegistry.Register("Wanted.Tick", Tick, TickRate.Every(TickMs));

        _wasEnabled = Enabled;
    }

    public static bool IsPolice(int serverId) => DutyGate.IsOnDutyAs(serverId, PoliceRole);

    public static int StarsOf(int serverId) => Heats.TryGetValue(serverId, out var heat) ? heat.Stars : 0;

    // Witness reports. The witness says who did what. The server checks the witness and the suspect are both
    // real, in the same routing bucket, and close enough for the witness to have seen it.
    private static void OnWitness([FromSource] Player source, int suspect, int crime)
    {
        if (!Enabled
            || suspect == source.Handle
            || crime is not ((int)WantedCrime.Shots or (int)WantedCrime.Carjack)
            || !TakeWitnessAllowance(source.Handle))
        {
            return;
        }

        if (IsPolice(suspect))
        {
            return;
        }

        var range = ServerConfig.Value(WantedSettings.WitnessRange) + RangeSlack;

        if (!Near(source.Handle, suspect, range, out var suspectCoords))
        {
            Log.Debug($"[Wanted] Ignored a report from {source.Name} ({source.Handle}) about {suspect}: not within {range:0}m of them.");

            return;
        }

        var kind = (WantedCrime)crime;
        var cooldown = kind == WantedCrime.Shots ? ShotsCooldownMs : CarjackCooldownMs;

        if (!TakeCooldown(((long)suspect * 8) + crime, cooldown))
        {
            // Already counted, but a cop seeing it still locks the suspect.
            if (IsPolice(source.Handle))
            {
                Seen(suspect, suspectCoords);
            }

            return;
        }

        float heat = kind == WantedCrime.Shots
            ? ServerConfig.Value(WantedSettings.ShotsHeat)
            : ServerConfig.Value(WantedSettings.CarjackHeat);

        var byPolice = IsPolice(source.Handle);

        if (byPolice)
        {
            heat *= Math.Max(1f, ServerConfig.Value(WantedSettings.PoliceWitnessMultiplier));
        }

        Log.Info($"[Wanted] {Name(suspect)} ({suspect}): {Describe(kind)}, seen by {source.Name} ({source.Handle}){(byPolice ? ", on-duty police" : string.Empty)}.");

        AddHeat(suspect, heat, kind, suspectCoords, byPolice);
    }

    private static void OnSighting([FromSource] Player source, string suspects)
    {
        if (!Enabled || string.IsNullOrEmpty(suspects) || suspects.Length > 2048 || !IsPolice(source.Handle))
        {
            return;
        }

        var now = Now();

        if (LastSighting.TryGetValue(source.Handle, out var at) && now - at < SightingMinimumGapMs)
        {
            return;
        }

        LastSighting[source.Handle] = now;

        var range = ServerConfig.Value(WantedSettings.SightRange) + RangeSlack;

        foreach (var part in suspects.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var suspect)
                || suspect == source.Handle
                || !Heats.TryGetValue(suspect, out var heat)
                || heat.Stars == 0
                || !Near(source.Handle, suspect, range, out var coords))
            {
                continue;
            }

            Seen(suspect, coords);
        }
    }

    // Assault, straight from the game. The sender is the attacker; the hit entity is resolved to a player.
    private static void OnDamage(MessagePackBuffer? sender, MessagePackBuffer? data)
    {
        if (!Enabled || data is null || Sender(sender) is not int attacker || IsPolice(attacker))
        {
            return;
        }

        var fields = Read<Dictionary<string, MessagePackBuffer>>(data);

        if (fields is null || !TryNumber(fields, "hitGlobalId", out var networkId) || networkId <= 0)
        {
            return;
        }

        var entity = Native.NetworkGetEntityFromNetworkId((int)networkId);

        if (entity == 0 || !Native.DoesEntityExist(entity))
        {
            return;
        }

        var victim = ConnectedPlayers.Owning(ConnectedPlayers.All(), entity);

        if (victim is null || victim.ServerId == attacker)
        {
            return;
        }

        if (!Near(victim.ServerId, attacker, MaxAssaultRange, out var attackerCoords))
        {
            return;
        }

        if (!TakeCooldown(((long)attacker * 1_000_000) + victim.ServerId, AssaultCooldownMs))
        {
            return;
        }

        var onPolice = IsPolice(victim.ServerId);
        var kind = onPolice ? WantedCrime.AssaultPolice : WantedCrime.Assault;
        float heat = onPolice
            ? ServerConfig.Value(WantedSettings.AssaultPoliceHeat)
            : ServerConfig.Value(WantedSettings.AssaultHeat);

        Log.Info($"[Wanted] {Name(attacker)} ({attacker}): {Describe(kind)}, hurt {victim.Name} ({victim.ServerId}).");

        AddHeat(attacker, heat, kind, attackerCoords, onPolice);
    }

    private static void AddHeat(int suspect, float amount, WantedCrime kind, Vector3 coords, bool seenByPolice)
    {
        if (amount <= 0f)
        {
            return;
        }

        var heat = Get(suspect);
        var now = Now();

        heat.Score = Math.Min(MaxHeat, heat.Score + amount);
        heat.LastKnown = coords;
        heat.LastCrimeAt = now;

        if (seenByPolice)
        {
            heat.LastSeenAt = now;
        }

        Publish(suspect, heat);

        Dispatch(suspect, heat, kind, coords);
    }

    private static void Seen(int suspect, Vector3 coords)
    {
        if (!Heats.TryGetValue(suspect, out var heat))
        {
            return;
        }

        heat.LastSeenAt = Now();
        heat.LastKnown = coords;
    }

    private static void Dispatch(int suspect, Heat heat, WantedCrime kind, Vector3 coords)
    {
        var name = Name(suspect);

        foreach (var player in ConnectedPlayers.All())
        {
            if (player.ServerId == suspect || !IsPolice(player.ServerId))
            {
                continue;
            }

            API.EmitClient(player.ServerId, WantedEvents.Dispatch, suspect, name, (int)kind, coords.X, coords.Y, coords.Z, heat.Stars);
        }
    }

    private static void Tick()
    {
        var enabled = Enabled;

        if (enabled != _wasEnabled)
        {
            _wasEnabled = enabled;
            OnSettingsChanged();
        }

        if (!enabled)
        {
            return;
        }

        var now = Now();
        var evadeMs = Math.Max(0, ServerConfig.Value(WantedSettings.EvadeSeconds)) * 1000;
        var decayMs = Math.Max(1, ServerConfig.Value(WantedSettings.DecaySeconds)) * 1000;

        List<int>? gone = null;

        foreach (var (serverId, heat) in Heats)
        {
            if (!Native.DoesPlayerExist(Targets.Id(serverId)))
            {
                (gone ??= []).Add(serverId);
                continue;
            }

            if (heat.Stars == 0)
            {
                // Heat below one star just cools off quietly.
                if (heat.Score > 0f && now - heat.LastCrimeAt > evadeMs)
                {
                    heat.Score = 0f;
                }

                continue;
            }

            var quietSince = Math.Max(heat.LastSeenAt, heat.LastCrimeAt);

            if (now - quietSince < evadeMs)
            {
                heat.NextDecayAt = 0;
                continue;
            }

            if (heat.NextDecayAt == 0)
            {
                heat.NextDecayAt = now;
            }

            if (now < heat.NextDecayAt)
            {
                continue;
            }

            // One level at a time, rather than wiping everything once out of sight.
            heat.Score = StarThresholds[heat.Stars - 1];
            heat.NextDecayAt = now + decayMs;

            Publish(serverId, heat);

            if (heat.Stars == 0)
            {
                Log.Info($"[Wanted] {Name(serverId)} ({serverId}) lost the police.");
            }
        }

        if (gone is not null)
        {
            foreach (var serverId in gone)
            {
                Forget(serverId);
            }
        }

        if (++_ticks % BroadcastEveryTicks == 0)
        {
            BroadcastSuspects(now);
        }
    }

    // Every on-duty officer gets the whole list, so their blips match the server and nothing is left behind.
    private static void BroadcastSuspects(int now)
    {
        var rows = new List<string>();

        foreach (var (serverId, heat) in Heats)
        {
            if (heat.Stars == 0)
            {
                continue;
            }

            var locked = now - heat.LastSeenAt < LockMs;
            var coords = heat.LastKnown;

            if (locked && Targets.PedOf(serverId) is { } ped)
            {
                coords = Native.GetEntityCoords(ped);
            }

            rows.Add(WantedSuspect.Format(serverId, heat.Stars, coords.X, coords.Y, coords.Z, locked, Name(serverId)));
        }

        var payload = rows.ToArray();

        foreach (var player in ConnectedPlayers.All())
        {
            var police = IsPolice(player.ServerId);

            if (police)
            {
                if (rows.Count > 0 || PoliceShown.Contains(player.ServerId))
                {
                    API.EmitClient(player.ServerId, WantedEvents.Suspects, payload);
                }

                if (rows.Count > 0)
                {
                    PoliceShown.Add(player.ServerId);
                }
                else
                {
                    PoliceShown.Remove(player.ServerId);
                }
            }
            else if (PoliceShown.Remove(player.ServerId))
            {
                // Just went off duty: clear their map.
                API.EmitClient(player.ServerId, WantedEvents.Suspects, Array.Empty<string>());
            }
        }
    }

    private static void OnDutyChanged(int serverId)
    {
        if (!Native.DoesPlayerExist(Targets.Id(serverId)))
        {
            return;
        }

        var police = Enabled && IsPolice(serverId);

        ServerStateBags.SetPlayer(serverId, PlayerStateKeys.LeoOnDuty, police);

        // Officers never carry stars.
        if (police && Heats.TryGetValue(serverId, out var heat) && heat.Stars > 0)
        {
            heat.Score = 0f;
            Publish(serverId, heat);
        }
    }

    private static void OnSettingsChanged()
    {
        var enabled = Enabled;

        foreach (var player in ConnectedPlayers.All())
        {
            ServerStateBags.SetPlayer(player.ServerId, PlayerStateKeys.LeoOnDuty, enabled && IsPolice(player.ServerId));

            if (!enabled && Heats.TryGetValue(player.ServerId, out var heat))
            {
                heat.Score = 0f;
                Publish(player.ServerId, heat);
            }
        }
    }

    // /clearwanted [id]: the console, staff, or an on-duty officer. No id means yourself.
    private static void OnClearCommand([FromSource] int source, [FromRawCommand] string raw)
    {
        if (!MayManage(source))
        {
            Reply(source, "You must be on duty as police, or staff, to clear a wanted level.");
            return;
        }

        var args = Args(raw);
        var target = args.Length > 1 && int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : source;

        if (target <= 0 || !Native.DoesPlayerExist(Targets.Id(target)))
        {
            Reply(source, "Usage: /clearwanted [server id]");
            return;
        }

        SetStars(target, 0);

        Log.Info($"[Wanted] {(source == 0 ? "The console" : Name(source))} cleared the wanted level of {Name(target)} ({target}).");
        Reply(source, $"Cleared the wanted level of {Name(target)}.");
    }

    // /setwanted <id> <stars>: the console or staff, for testing and for admin scenes.
    private static void OnSetCommand([FromSource] int source, [FromRawCommand] string raw)
    {
        if (source != 0 && !ServerPermissions.IsPlayerAllowed(Targets.Id(source), Global.Staff))
        {
            Reply(source, "Only staff can set a wanted level.");
            return;
        }

        var args = Args(raw);

        if (args.Length < 3
            || !int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var target)
            || !int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var stars)
            || !Native.DoesPlayerExist(Targets.Id(target)))
        {
            Reply(source, "Usage: /setwanted <server id> <0-5>");
            return;
        }

        if (!Enabled)
        {
            Reply(source, "The wanted system is off (vMenu.Enhanced.Wanted.Enabled).");
            return;
        }

        SetStars(target, Math.Clamp(stars, 0, 5));

        Log.Info($"[Wanted] {(source == 0 ? "The console" : Name(source))} set {Name(target)} ({target}) to {stars} star(s).");
        Reply(source, $"{Name(target)} now has {Math.Clamp(stars, 0, 5)} star(s).");
    }

    private static void SetStars(int serverId, int stars)
    {
        var heat = Get(serverId);
        var now = Now();

        heat.Score = StarThresholds[stars];
        heat.LastCrimeAt = now;
        heat.NextDecayAt = 0;

        if (Targets.PedOf(serverId) is { } ped)
        {
            heat.LastKnown = Native.GetEntityCoords(ped);
        }

        Publish(serverId, heat);
    }

    private static bool MayManage(int source) =>
        source == 0 || IsPolice(source) || ServerPermissions.IsPlayerAllowed(Targets.Id(source), Global.Staff);

    private static void Reply(int source, string message)
    {
        if (source == 0)
        {
            Log.Info("[Wanted] " + message);
            return;
        }

        API.EmitClient(source, "chat:addMessage", new Dictionary<string, object>
        {
            ["args"] = new[] { "^4vMenu", message },
        });
    }

    private static string[] Args(string? raw) =>
        (raw ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static void Publish(int serverId, Heat heat)
    {
        var stars = Stars(heat.Score);

        if (stars == heat.Stars && heat.Published)
        {
            return;
        }

        heat.Stars = stars;
        heat.Published = true;

        ServerStateBags.SetPlayer(serverId, PlayerStateKeys.Wanted, stars);
    }

    private static int Stars(float score)
    {
        for (var stars = StarThresholds.Length - 1; stars > 0; stars--)
        {
            if (score >= StarThresholds[stars])
            {
                return stars;
            }
        }

        return 0;
    }

    private static Heat Get(int serverId)
    {
        if (!Heats.TryGetValue(serverId, out var heat))
        {
            heat = new Heat();
            Heats[serverId] = heat;
        }

        return heat;
    }

    // Both players exist, share a routing bucket, and are within range of each other, by the server's own positions.
    private static bool Near(int a, int b, float range, out Vector3 bCoords)
    {
        bCoords = default;

        if (Targets.PedOf(a) is not { } pedA || Targets.PedOf(b) is not { } pedB)
        {
            return false;
        }

        if (Native.GetPlayerRoutingBucket(Targets.Id(a)) != Native.GetPlayerRoutingBucket(Targets.Id(b)))
        {
            return false;
        }

        bCoords = Native.GetEntityCoords(pedB);

        return Vector3.Distance(Native.GetEntityCoords(pedA), bCoords) <= range;
    }

    private static bool TakeCooldown(long key, int cooldownMs)
    {
        var now = Now();

        if (Cooldowns.TryGetValue(key, out var at) && now - at < cooldownMs)
        {
            return false;
        }

        Cooldowns[key] = now;

        if (Cooldowns.Count > 4096)
        {
            PruneCooldowns(now);
        }

        return true;
    }

    private static void PruneCooldowns(int now)
    {
        var stale = new List<long>();

        foreach (var (key, at) in Cooldowns)
        {
            if (now - at > CarjackCooldownMs)
            {
                stale.Add(key);
            }
        }

        foreach (var key in stale)
        {
            Cooldowns.Remove(key);
        }
    }

    private static bool TakeWitnessAllowance(int witness)
    {
        var now = Environment.TickCount;
        var burst = WitnessBursts.For(witness, now, WitnessBurstWindowMs);

        if (burst.Count >= WitnessBurstAllowance)
        {
            return false;
        }

        burst.Add(now);

        return true;
    }

    private static void Forget(int serverId)
    {
        Heats.Remove(serverId);
        LastSighting.Remove(serverId);
        PoliceShown.Remove(serverId);
        WitnessBursts.Forget(serverId);
    }

    private static void OnPlayerDropped([FromSource] int source, string? reason = null)
    {
        if (source > 0)
        {
            Forget(source);
        }
    }

    private static string Name(int serverId)
    {
        var name = Native.GetPlayerName(Targets.Id(serverId));

        return string.IsNullOrWhiteSpace(name) ? $"#{serverId}" : name;
    }

    private static string Describe(WantedCrime kind) => kind switch
    {
        WantedCrime.Shots => "shots fired",
        WantedCrime.Carjack => "carjacking",
        WantedCrime.Assault => "assault",
        WantedCrime.AssaultPolice => "assault on an officer",
        _ => "crime",
    };

    private static int Now() => Native.GetGameTimer();

    private static int? Sender(MessagePackBuffer? sender)
    {
        if (sender is null)
        {
            return null;
        }

        if (Read<string>(sender) is string text)
        {
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
        }

        return TryNumber(sender, out var number) && number > 0 ? (int)number : null;
    }

    private static bool TryNumber(Dictionary<string, MessagePackBuffer> fields, string name, out double value)
    {
        value = 0;

        return fields.TryGetValue(name, out var field) && TryNumber(field, out value);
    }

    private static bool TryNumber(MessagePackBuffer field, out double value)
    {
        try
        {
            value = field.DeserializeTo<double>(true);

            return double.IsFinite(value);
        }
        catch (Exception)
        {
            value = 0;

            return false;
        }
    }

    private static T? Read<T>(MessagePackBuffer value)
        where T : class
    {
        try
        {
            return value.DeserializeTo<T>(true);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private sealed class Heat
    {
        public float Score { get; set; }

        public int Stars { get; set; }

        public bool Published { get; set; }

        public Vector3 LastKnown { get; set; }

        public int LastCrimeAt { get; set; }

        public int LastSeenAt { get; set; }

        public int NextDecayAt { get; set; }
    }
}
