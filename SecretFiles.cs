using System;
using System.Collections.Generic;
using System.IO;

namespace Orbweaver
{
    // CB-423: the one list of files that hold a secret.
    internal static class SecretFiles
    {
        internal static IEnumerable<string> Paths(string directory) => Array.Empty<string>();

        internal static void TightenExisting(string directory) { }
    }
}
