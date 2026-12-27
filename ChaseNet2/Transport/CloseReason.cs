namespace ChaseNet2.Transport
{
    /// <summary>
    /// Why a connection is over. The first four are also sent on the wire as the reason a server refused a ticket.
    /// </summary>
    public enum CloseReason : byte
    {
        /// <summary>It is not over.</summary>
        None = 0,
        ServerFull = 1,
        TicketExpired = 2,
        /// <summary>The ticket let somebody in already; a new one is needed.</summary>
        TicketUsed = 3,
        /// <summary>Nobody answered: a wrong address, a closed port, or a ticket meant for another server.</summary>
        NoAnswer = 4,
        /// <summary><see cref="ConnectionManager.RemoveConnection"/> or <see cref="ConnectionManager.Dispose"/> on this side.</summary>
        ClosedHere = 5,
        ClosedByPeer = 6,
    }
}
