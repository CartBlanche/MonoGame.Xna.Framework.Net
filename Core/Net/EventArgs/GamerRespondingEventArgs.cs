using System;

namespace Microsoft.Xna.Framework.Net
{
    /// <summary>
    /// Event arguments for when a gamer who had gone quiet (<see cref="NetworkSession.GamerNotResponding"/>) is heard from again.
    /// </summary>
    public class GamerRespondingEventArgs : EventArgs
    {
        /// <summary>
        /// Gets the gamer who is answering again.
        /// </summary>
        public NetworkGamer Gamer { get; }

        internal GamerRespondingEventArgs(NetworkGamer gamer)
        {
            Gamer = gamer;
        }
    }
}
