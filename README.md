Persona Age Verifier
 Periodically checks every connected player's account age against
 http://api.emulatornexus.com/v1/rome/persona/{name}/stats
 (same endpoint/calculation used by the accompanying Discord bot's
 /age command: i27_01 = days since Jan 1, 2008 = account creation date).

 Players whose lookup fails (persona not found / API error) are
 treated as "too new to play" and permanently banned.

 This plugin file is part of PRoCon.

 BFBC2 PRoCon is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.

 BFBC2 PRoCon is distributed in the hope that it will be useful,
 but WITHOUT ANY WARRANTY; without even the implied warranty of
 MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 GNU General Public License for more details.

 IMPORTANT CAVEATS:
 - "Error" from the API can mean the persona genuinely doesn't exist
(likely a very new/throwaway account) OR it can mean a transient
network hiccup on your server's end. To reduce false-positive bans
from the latter, this plugin retries once (on the next check cycle)
before banning by default - see "Retry Once Before Banning" below.
 - Bans issued here are permanent (banList.add ... perm) and use
Nameban, matching the ban style used elsewhere in this codebase.
Verify this behaves as expected on your server/build before
relying on it unattended.
<img width="1088" height="287" alt="image" src="https://github.com/user-attachments/assets/4ca0ecc3-3e38-4704-bcfb-0eb893e5c37d" />
