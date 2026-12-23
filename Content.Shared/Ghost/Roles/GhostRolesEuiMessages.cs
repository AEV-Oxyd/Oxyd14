using Content.Shared.Eui;
using Content.Shared.Roles;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared.Ghost.Roles
{
    [NetSerializable, Serializable]
    public struct GhostRoleInfo
    {
        public uint Identifier { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string Rules { get; set; }

        /// <summary>
        /// Prototype ID used for per-role preferences (entity prototype ID or GhostRolePrototype ID).
        /// </summary>
        public string PreferenceId { get; set; }

        /// <summary>
        /// Whether this player has opted into lottery alert popups for this role.
        /// </summary>
        public bool AlertPreference { get; set; }

        /// <summary>
        /// Category used to group ghost roles in the selector UI.
        /// </summary>
        public GhostRoleCategory Category { get; set; }

        /// <summary>
        /// A list of all antag and job prototype IDs of the ghost role and its mind role(s).
        /// </summary>
        public (List<ProtoId<JobPrototype>>?,List<ProtoId<AntagPrototype>>?)  RolePrototypes;

        /// <inheritdoc cref="GhostRoleKind"/>
        public GhostRoleKind Kind { get; set; }

        /// <summary>
        /// if <see cref="Kind"/> is <see cref="GhostRoleKind.RaffleInProgress"/>, specifies how many players are currently
        /// in the raffle for this role.
        /// </summary>
        public uint RafflePlayerCount { get; set; }

        /// <summary>
        /// if <see cref="Kind"/> is <see cref="GhostRoleKind.RaffleInProgress"/>, specifies when raffle finishes.
        /// </summary>
        public TimeSpan RaffleEndTime { get; set; }

    }

    [NetSerializable, Serializable]
    public sealed class GhostRolesEuiState : EuiStateBase
    {
        public GhostRoleInfo[] GhostRoles { get; }

        public GhostRolesEuiState(GhostRoleInfo[] ghostRoles)
        {
            GhostRoles = ghostRoles;
        }
    }

    [NetSerializable, Serializable]
    public sealed class RequestGhostRoleMessage : EuiMessageBase
    {
        public uint Identifier { get; }

        public RequestGhostRoleMessage(uint identifier)
        {
            Identifier = identifier;
        }
    }

    [NetSerializable, Serializable]
    public sealed class FollowGhostRoleMessage : EuiMessageBase
    {
        public uint Identifier { get; }

        public FollowGhostRoleMessage(uint identifier)
        {
            Identifier = identifier;
        }
    }

    [NetSerializable, Serializable]
    public sealed class LeaveGhostRoleRaffleMessage : EuiMessageBase
    {
        public uint Identifier { get; }

        public LeaveGhostRoleRaffleMessage(uint identifier)
        {
            Identifier = identifier;
        }
    }

    [NetSerializable, Serializable]
    public sealed class SetGhostRolePreferenceMessage : EuiMessageBase
    {
        public string PreferenceId { get; }
        public bool Enabled { get; }

        public SetGhostRolePreferenceMessage(string preferenceId, bool enabled)
        {
            PreferenceId = preferenceId;
            Enabled = enabled;
        }
    }

    /// <summary>
    /// Sent from server to opted-in ghost sessions when a ghost role or raffle becomes available.
    /// </summary>
    [NetSerializable, Serializable]
    public sealed class GhostRoleLotteryAlertEvent : EntityEventArgs
    {
        public uint Identifier { get; }
        public string PreferenceId { get; }
        public string Name { get; }
        public string Description { get; }
        public string Rules { get; }
        public GhostRoleCategory Category { get; }
        public bool IsRaffle { get; }

        public GhostRoleLotteryAlertEvent(
            uint identifier,
            string preferenceId,
            string name,
            string description,
            string rules,
            GhostRoleCategory category,
            bool isRaffle)
        {
            Identifier = identifier;
            PreferenceId = preferenceId;
            Name = name;
            Description = description;
            Rules = rules;
            Category = category;
            IsRaffle = isRaffle;
        }
    }

    [NetSerializable, Serializable]
    public enum GhostRoleCategory : byte
    {
        Antagonistic,
        Neutral,
        FriendlyNpc,
    }

    /// <summary>
    /// Determines whether a ghost role is a raffle role, and if it is, whether it's running.
    /// </summary>
    [NetSerializable, Serializable]
    public enum GhostRoleKind
    {
        /// <summary>
        /// Role is not a raffle role and can be taken immediately.
        /// </summary>
        FirstComeFirstServe,

        /// <summary>
        /// Role is a raffle role, but raffle hasn't started yet.
        /// </summary>
        RaffleReady,

        /// <summary>
        ///  Role is raffle role and currently being raffled, but player hasn't joined raffle.
        /// </summary>
        RaffleInProgress,

        /// <summary>
        /// Role is raffle role and currently being raffled, and player joined raffle.
        /// </summary>
        RaffleJoined
    }
}
