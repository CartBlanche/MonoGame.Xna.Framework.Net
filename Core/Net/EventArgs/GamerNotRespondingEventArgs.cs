using System;

namespace Microsoft.Xna.Framework.Net
{
    /// <summary>
    /// Event arguments for when a gamer has gone quiet: nothing has been heard from them for longer than
    /// <see cref="NetworkSession.NotRespondingTimeout"/>. The session drops them after a few more seconds if
    /// they stay quiet (<see cref="NetworkSession.GamerLeft"/>), or raises <see cref="NetworkSession.GamerResponding"/>
    /// if they come back.
    /// </summary>
    public class GamerNotRespondingEventArgs : EventArgs
    {
        /// <summary>
        /// Gets the gamer who has gone quiet.
        /// </summary>
        public NetworkGamer Gamer { get; }

        /// <summary>
        /// Gets how long it was since anything was heard from the gamer when this was raised.
        /// </summary>
        public TimeSpan SilentFor { get; }

        internal GamerNotRespondingEventArgs(NetworkGamer gamer, TimeSpan silentFor)
        {
            Gamer = gamer;
            SilentFor = silentFor;
        }
    }
}
