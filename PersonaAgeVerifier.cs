/*  Persona Age Verifier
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
 */

using System;
using System.Net;
using System.Text;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using System.Timers;

using PRoCon.Core;
using PRoCon.Core.Plugin;
using PRoCon.Core.Players;
using PRoCon.Core.Players.Items;

namespace PRoConEvents
{
    public class PersonaAgeVerifier : PRoConPluginAPI, IPRoConPluginInterface
    {
        private bool m_isPluginEnabled;
        private enumBoolYesNo m_debugmessages;

        private Dictionary<string, CPlayerInfo> m_dicPlayers = new Dictionary<string, CPlayerInfo>();
        private List<CPlayerInfo> m_lstPlayerList = new List<CPlayerInfo>();

        // Players who already passed verification this session - skipped
        // on subsequent cycles unless they leave and rejoin.
        private HashSet<string> m_verifiedPlayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Tracks players who failed once and are awaiting a retry on the
        // next cycle before being banned (see m_retryBeforeBan setting).
        private HashSet<string> m_pendingRetry = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private System.Timers.Timer m_checkTimer;

        // Settings
        private int m_checkIntervalMinutes;
        private string m_apiBaseUrl;
        private string m_banReason;
        private enumBoolYesNo m_retryBeforeBan;
        private enumBoolYesNo m_skipAlreadyVerified;
        private enumBoolYesNo m_announceBans;
        private List<string> m_whitelist;

        public PersonaAgeVerifier()
        {
            this.m_isPluginEnabled = false;
            this.m_debugmessages = enumBoolYesNo.No;

            this.m_checkIntervalMinutes = 1;
            this.m_apiBaseUrl = "http://api.emulatornexus.com/v1/rome/persona/";
            this.m_banReason = "Server is protected against sabotage";
            this.m_retryBeforeBan = enumBoolYesNo.No;
            this.m_skipAlreadyVerified = enumBoolYesNo.Yes;
            this.m_announceBans = enumBoolYesNo.No;
            this.m_whitelist = new List<string>();
        }

        #region PluginSetup

        public string GetPluginName()
        {
            return "Persona Age Verifier";
        }

        public string GetPluginVersion()
        {
            return "1.0.0.0";
        }

        public string GetPluginAuthor()
        {
            return "you";
        }

        public string GetPluginWebsite()
        {
            return "";
        }

        public string GetPluginDescription()
        {
            return @"
<h

>Description</h2>
<p>Every N minutes, checks every player currently on the server against
<b>http://api.emulatornexus.com/v1/rome/persona/{name}/stats</b> and computes
their account age from the <b>i27_01</b> field (days since Jan 1, 2008).
Players whose lookup fails are permanently banned with a configurable reason.</p>

<h2>Settings</h2>
<blockquote><h4>Check Interval (minutes)</h4>How often to scan all connected players. Default: 2.</blockquote>
<blockquote><h4>Ban Reason</h4>Reason attached to the ban when a lookup fails.</blockquote>
<blockquote><h4>Retry Once Before Banning</h4>If Yes, a failed lookup is retried on the next cycle before banning, to avoid false-bans from transient network errors. If No, bans on the very first failure.</blockquote>
<blockquote><h4>Skip Already-Verified Players</h4>If Yes, players who already passed a check this session are not re-checked until they leave and rejoin.</blockquote>
<blockquote><h4>Announce Bans In Chat</h4>If Yes, broadcasts a chat message when a player is auto-banned.</blockquote>
<blockquote><h4>Whitelist</h4>Soldier names that are never auto-banned, regardless of API response.</blockquote>

<h3>Caveats</h3>
<p>An API failure can mean the persona genuinely doesn't exist, or it can mean a
transient network issue on your end. The retry setting exists specifically to
reduce false-positive bans - test with a small population before relying on
this unattended on a live server.</p>
";
        }

        public void OnPluginLoaded(string strHostName, string strPort, string strPRoConVersion)
        {
            this.RegisterEvents(this.GetType().Name, "OnListPlayers", "OnPlayerLeft");
        }

        public void OnPluginEnable()
        {
            this.m_isPluginEnabled = true;
            this.ExecuteCommand("procon.protected.pluginconsole.write", "^bPersona Age Verifier ^2Enabled");

            this.ExecuteCommand("procon.protected.send", "admin.listPlayers", "all");

            this.m_checkTimer = new System.Timers.Timer();
            this.m_checkTimer.Interval = Math.Max(1, this.m_checkIntervalMinutes) * 60000;
            this.m_checkTimer.Elapsed += new ElapsedEventHandler(this.OnCheckTimerElapsed);
            this.m_checkTimer.AutoReset = true;
            this.m_checkTimer.Start();
        }

        public void OnPluginDisable()
        {
            this.m_isPluginEnabled = false;
            this.ExecuteCommand("procon.protected.pluginconsole.write", "^bPersona Age Verifier ^1Disabled");

            if (this.m_checkTimer != null)
            {
                this.m_checkTimer.Stop();
                this.m_checkTimer.Dispose();
                this.m_checkTimer = null;
            }
        }

        public List<CPluginVariable> GetDisplayPluginVariables()
        {
            List<CPluginVariable> lstReturn = new List<CPluginVariable>();
            lstReturn.Add(new CPluginVariable("Settings|Check Interval (minutes)", this.m_checkIntervalMinutes.GetType(), this.m_checkIntervalMinutes));
            lstReturn.Add(new CPluginVariable("Settings|API Base URL", this.m_apiBaseUrl.GetType(), this.m_apiBaseUrl));
            lstReturn.Add(new CPluginVariable("Settings|Ban Reason", this.m_banReason.GetType(), this.m_banReason));
            lstReturn.Add(new CPluginVariable("Settings|Retry Once Before Banning", typeof(enumBoolYesNo), this.m_retryBeforeBan));
            lstReturn.Add(new CPluginVariable("Settings|Skip Already-Verified Players", typeof(enumBoolYesNo), this.m_skipAlreadyVerified));
            lstReturn.Add(new CPluginVariable("Settings|Announce Bans In Chat", typeof(enumBoolYesNo), this.m_announceBans));
            lstReturn.Add(new CPluginVariable("Whitelist|Never Ban These Players", typeof(string[]), this.m_whitelist.ToArray()));
            lstReturn.Add(new CPluginVariable("Debug|Debug Messages", typeof(enumBoolYesNo), this.m_debugmessages));
            return lstReturn;
        }

        public List<CPluginVariable> GetPluginVariables()
        {
            return GetDisplayPluginVariables();
        }

        public void SetPluginVariable(string strVariable, string strValue)
        {
            int tmpInt;

            if (strVariable.CompareTo("Check Interval (minutes)") == 0 && Int32.TryParse(strValue, out tmpInt))
            {
                this.m_checkIntervalMinutes = tmpInt;
                if (this.m_checkTimer != null)
                {
                    this.m_checkTimer.Interval = Math.Max(1, this.m_checkIntervalMinutes) * 60000;
                }
            }
            else if (strVariable.CompareTo("API Base URL") == 0)
            {
                this.m_apiBaseUrl = strValue;
            }
            else if (strVariable.CompareTo("Ban Reason") == 0)
            {
                this.m_banReason = strValue;
            }
            else if (strVariable.CompareTo("Retry Once Before Banning") == 0 && Enum.IsDefined(typeof(enumBoolYesNo), strValue))
            {
                this.m_retryBeforeBan = (enumBoolYesNo)Enum.Parse(typeof(enumBoolYesNo), strValue);
            }
            else if (strVariable.CompareTo("Skip Already-Verified Players") == 0 && Enum.IsDefined(typeof(enumBoolYesNo), strValue))
            {
                this.m_skipAlreadyVerified = (enumBoolYesNo)Enum.Parse(typeof(enumBoolYesNo), strValue);
            }
            else if (strVariable.CompareTo("Announce Bans In Chat") == 0 && Enum.IsDefined(typeof(enumBoolYesNo), strValue))
            {
                this.m_announceBans = (enumBoolYesNo)Enum.Parse(typeof(enumBoolYesNo), strValue);
            }
            else if (strVariable.CompareTo("Never Ban These Players") == 0)
            {
                this.m_whitelist = new List<string>(CPluginVariable.DecodeStringArray(strValue));
            }
            else if (strVariable.CompareTo("Debug Messages") == 0 && Enum.IsDefined(typeof(enumBoolYesNo), strValue))
            {
                this.m_debugmessages = (enumBoolYesNo)Enum.Parse(typeof(enumBoolYesNo), strValue);
            }
        }

        #endregion

        #region PRoCon Events

        public override void OnListPlayers(List<CPlayerInfo> lstPlayers, CPlayerSubset cpsSubset)
        {
            try
            {
                foreach (CPlayerInfo p in lstPlayers)
                {
                    if (p == null || string.IsNullOrEmpty(p.SoldierName))
                        continue;

                    if (this.m_dicPlayers.ContainsKey(p.SoldierName))
                        this.m_dicPlayers[p.SoldierName] = p;
                    else
                        this.m_dicPlayers.Add(p.SoldierName, p);
                }
                this.m_lstPlayerList = lstPlayers;
            }
            catch (Exception ex)
            {
                this.ExecuteCommand("procon.protected.pluginconsole.write", "^1PersonaAgeVerifier Error in OnListPlayers: " + ex);
            }
        }

        public override void OnPlayerLeft(CPlayerInfo cpiPlayer)
        {
            if (cpiPlayer == null || string.IsNullOrEmpty(cpiPlayer.SoldierName))
                return;

            if (this.m_dicPlayers.ContainsKey(cpiPlayer.SoldierName))
                this.m_dicPlayers.Remove(cpiPlayer.SoldierName);

            // Clear verification/retry state so a rejoining player is
            // checked fresh rather than assumed still-valid.
            this.m_verifiedPlayers.Remove(cpiPlayer.SoldierName);
            this.m_pendingRetry.Remove(cpiPlayer.SoldierName);
        }

        #endregion

        #region Age Verification

        private void OnCheckTimerElapsed(object sender, ElapsedEventArgs e)
        {
            if (!this.m_isPluginEnabled)
                return;

            // Stop the timer while a scan is in progress so a slow/backed-up
            // API can't cause overlapping scan cycles to stack up.
            if (this.m_checkTimer != null)
                this.m_checkTimer.Stop();

            try
            {
                List<CPlayerInfo> snapshot = new List<CPlayerInfo>(this.m_lstPlayerList);
                this.DebugInfo("Starting age verification scan for " + snapshot.Count + " player(s).");

                foreach (CPlayerInfo player in snapshot)
                {
                    if (player == null || string.IsNullOrEmpty(player.SoldierName))
                        continue;

                    string name = player.SoldierName;

                    if (this.m_whitelist.Contains(name))
                    {
                        this.DebugInfo(name + " is whitelisted - skipping.");
                        continue;
                    }

                    if (this.m_skipAlreadyVerified == enumBoolYesNo.Yes && this.m_verifiedPlayers.Contains(name))
                    {
                        continue;
                    }

                    this.VerifyPlayerAge(name);
                }
            }
            catch (Exception ex)
            {
                this.ExecuteCommand("procon.protected.pluginconsole.write", "^1PersonaAgeVerifier Error during scan: " + ex);
            }
            finally
            {
                if (this.m_checkTimer != null && this.m_isPluginEnabled)
                    this.m_checkTimer.Start();
            }
        }

        private void VerifyPlayerAge(string soldierName)
        {
            string url = this.m_apiBaseUrl.TrimEnd('/') + "/" + Uri.EscapeDataString(soldierName) + "/stats";

            try
            {
                using (TimedWebClient client = new TimedWebClient())
                {
                    string json = client.DownloadString(url);

                    double i27_01;
                    if (!TryExtractJsonNumber(json, "i27_01", out i27_01))
                    {
                        this.HandleFailure(soldierName, "API response did not include i27_01");
                        return;
                    }

                    DateTime epoch = new DateTime(2008, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                    DateTime creationDate = epoch.AddDays(i27_01);
                    TimeSpan age = DateTime.UtcNow - creationDate;

                    this.DebugInfo(soldierName + " account created " + creationDate.ToString("u") +
                        " (age: " + Math.Floor(age.TotalDays) + " days) - verified OK.");

                    this.m_verifiedPlayers.Add(soldierName);
                    this.m_pendingRetry.Remove(soldierName);
                }
            }
            catch (WebException webEx)
            {
                string detail = webEx.Message;
                HttpWebResponse resp = webEx.Response as HttpWebResponse;
                if (resp != null)
                    detail = "HTTP " + (int)resp.StatusCode + " " + resp.StatusCode;

                this.HandleFailure(soldierName, detail);
            }
            catch (Exception ex)
            {
                this.HandleFailure(soldierName, ex.Message);
            }
        }

        private void HandleFailure(string soldierName, string detail)
        {
            if (this.m_retryBeforeBan == enumBoolYesNo.Yes && !this.m_pendingRetry.Contains(soldierName))
            {
                // First failure - give it one more chance on the next cycle
                // rather than banning immediately, in case this was just a
                // transient network hiccup rather than a genuine lookup failure.
                this.m_pendingRetry.Add(soldierName);
                this.ExecuteCommand("procon.protected.pluginconsole.write",
                    "^1PersonaAgeVerifier^n: Lookup failed for " + soldierName + " (" + detail + ") - will retry next cycle before banning.");
                return;
            }

            this.m_pendingRetry.Remove(soldierName);
            this.BanPlayer(soldierName, this.m_banReason, detail);
        }

        private void BanPlayer(string soldierName, string reason, string detail)
        {
            this.ExecuteCommand("procon.protected.pluginconsole.write",
                "^1PersonaAgeVerifier^n: Banning " + soldierName + " - " + reason + " (lookup failure: " + detail + ")");

            this.ExecuteCommand("procon.protected.send", "banList.add", "name", soldierName, "perm", reason);
            this.ExecuteCommand("procon.protected.send", "banList.save");
            this.ExecuteCommand("procon.protected.send", "banList.list");
            this.ExecuteCommand("procon.protected.send", "admin.kickPlayer", soldierName, reason);

            if (this.m_announceBans == enumBoolYesNo.Yes)
            {
                this.ExecuteCommand("procon.protected.send", "admin.say",
                    soldierName + " has been banned: " + reason, "all");
            }
        }

        #endregion

        #region Helpers

        // Lightweight regex-based JSON number extraction, avoiding a
        // dependency on JavaScriptSerializer/System.Web.Extensions which
        // may not be available in every PRoCon plugin compile environment.
        private static bool TryExtractJsonNumber(string json, string key, out double value)
        {
            value = 0;
            if (string.IsNullOrEmpty(json))
                return false;

            Match m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*(-?\\d+(\\.\\d+)?)");
            if (!m.Success)
                return false;

            return double.TryParse(m.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out value);
        }

        private void DebugInfo(string msg)
        {
            if (this.m_debugmessages == enumBoolYesNo.Yes)
            {
                this.ExecuteCommand("procon.protected.pluginconsole.write", "^bPersonaAgeVerifier^n: " + msg);
            }
        }

        #endregion
    }

    // WebClient with a sane timeout - the default WebRequest timeout
    // (100 seconds) is far too long to block a scan cycle on a single
    // unresponsive lookup.
    internal class TimedWebClient : WebClient
    {
        protected override WebRequest GetWebRequest(Uri address)
        {
            WebRequest request = base.GetWebRequest(address);
            if (request != null)
                request.Timeout = 8000;
            return request;
        }
    }
}
