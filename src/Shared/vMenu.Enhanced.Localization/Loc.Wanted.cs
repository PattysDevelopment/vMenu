namespace vMenu.Enhanced.Localization;

public static partial class Loc
{
    public static class Wanted
    {
        [English("~b~Dispatch~s~: ~y~{player}~s~ ({stars}★), {crime}.")]
        public const string Dispatch = "wanted.dispatch";

        [English("~r~Wanted {stars}★~s~ for {crime}.")]
        public const string Charged = "wanted.charged";

        [English("~r~Wanted {stars}★~s~, set by staff.")]
        public const string ChargedByStaff = "wanted.charged.staff";

        [English("~b~Dispatch~s~: wanted suspect ~y~{player}~s~ ({stars}★) is back in the city.")]
        public const string Returned = "wanted.returned";

        [English("shots fired")]
        public const string CrimeShots = "wanted.crime.shots";

        [English("carjacking")]
        public const string CrimeCarjack = "wanted.crime.carjack";

        [English("assault")]
        public const string CrimeAssault = "wanted.crime.assault";

        [English("~r~officer assaulted~s~")]
        public const string CrimeAssaultPolice = "wanted.crime.assaultpolice";

        [English("Dispatch: {player}")]
        public const string DispatchBlip = "wanted.blip.dispatch";

        [English("Suspect: {player} ({stars}★)")]
        public const string SuspectBlip = "wanted.blip.suspect";

        [English("Last seen: {player} ({stars}★)")]
        public const string LastSeenBlip = "wanted.blip.lastseen";
    }
}
