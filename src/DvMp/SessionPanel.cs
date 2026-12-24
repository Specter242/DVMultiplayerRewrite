using System;
using System.Collections;
using System.Linq;
using System.Text;
using DV.UI;
using DV.UIFramework;
using DvMp.Api;
using DvMp.Core.Session;
using DvMp.Menu;
using UnityEngine;

namespace DvMp
{
    /// <summary>The native pause menu and optional tablet use the same roster and commands.</summary>
    internal static class SessionPanel
    {
        private const int PerPage = 2;
        private static int generation;
        private enum Screen { Roster, Browse, CrewMenu, Duties, Job, Lead, Driving, Role, Radio, Audience, Chat, Call }
        private static LocalReplica Local => DvMpApi.InSession ? Runner.Instance?.Local : null;
        public static int Pages => Math.Max(1, (DvMpApi.Players.Count + PerPage - 1) / PerPage);
        public static bool Ready => Crew.Read(Local, DvMpApi.LocalPlayerId).ready;
        public static string RoleName => Crew.Read(Local, DvMpApi.LocalPlayerId).role.ToString();

        internal static uint DriveToken => DrivingHandover.Read(Local, Local?.Players.RidingCar ?? 0).token;

        private static bool OtherClaim(LocalReplica local, uint car) =>
            local.Controls.Claimed != 0 && local.Controls.Claimed != car;

        internal static string DriveAction
        {
            get
            {
                var local = Local;
                uint car = local?.Players.RidingCar ?? 0;
                if (car == 0) return "Board a locomotive";
                var state = DrivingHandover.Read(local, car);
                if (state.driver == null) return "No driver in this cab";
                if (state.driver == local.PlayerId)
                    return state.requester == null ? "You are driving" : $"Pass controls to #{state.requester}";
                if (DrivingHandover.NeedsEngineer(local, car)) return "Mark ready as Engineer in this cab";
                if (OtherClaim(local, car)) return "Release previous claim";
                if (state.requester == local.PlayerId) return "Request pending";
                return state.requester == null ? $"Ask #{state.driver} to drive" : "Handover pending";
            }
        }

        internal static void Drive(uint displayedToken)
        {
            var local = Local;
            if (local == null) return;
            uint car = local.Players.RidingCar;
            var state = DrivingHandover.Read(local, car);
            if (state.token != displayedToken) return;
            if (displayedToken != 0 && state.driver == local.PlayerId)
                DrivingHandover.Respond(local, car, displayedToken, true);
            else if (DrivingHandover.NeedsEngineer(local, car)) return;
            else if (state.driver.HasValue && state.driver != local.PlayerId && OtherClaim(local, car))
                local.ReleaseDrive();
            else if (state.driver.HasValue && state.driver != local.PlayerId && displayedToken == 0)
                DrivingHandover.Request(local, car);
        }

        public static void NextRole()
        {
            if (Local is LocalReplica local)
                Crew.NextRole(local);
        }

        public static void ToggleReady()
        {
            if (Local is LocalReplica local)
                Crew.SetReady(local, !Ready);
        }

        private static readonly CrewCallout[] Calls = { CrewCallout.Stop, CrewCallout.BrakeCheck, CrewCallout.Ping, CrewCallout.Invite,
            CrewCallout.Couple, CrewCallout.SwitchSet, CrewCallout.ReadyToDepart, CrewCallout.RequestAuthority,
            CrewCallout.Acknowledge, CrewCallout.OneCar, CrewCallout.TwoCars, CrewCallout.FiveCars };
        private static uint InviteTarget(LocalReplica local)
        {
            if (local == null || string.IsNullOrWhiteSpace(Label(CrewJobs.Assignment(local, local.PlayerId)))) return 0;
            return CrewJobs.Selected(local, local.PlayerId);
        }

        internal static CrewCallout NextCall(CrewCallout call, ref uint invite)
        {
            var next = Calls[(Array.IndexOf(Calls, call) + 1) % Calls.Length];
            uint assigned = InviteTarget(Local);
            if (call == CrewCallout.Invite && assigned != 0 && invite != assigned) next = CrewCallout.Invite;
            invite = next == CrewCallout.Invite ? assigned : 0;
            return next == CrewCallout.Invite && invite == 0 ? CrewCallout.Couple : next;
        }

        internal static string CallLabel(CrewCallout call, uint invite)
        {
            if (call != CrewCallout.Invite) return CrewCallouts.Label(call);
            var local = Local;
            if (invite == 0 || invite != InviteTarget(local)) return "Crew changed";
            return "Invite to " + Label(CrewJobs.Assignment(local, local.PlayerId));
        }

        internal static bool SendCall(CrewCallout call, uint invite)
        {
            if (!(Local is LocalReplica local)) return false;
            if (call != CrewCallout.Invite) CrewCallouts.Send(local, call);
            else if (invite != InviteTarget(local) || !CrewJobs.Invite(local, invite))
            {
                MenuKit.Toast("Crew changed. Select your call again.");
                return false;
            }
            return true;
        }

        internal static string Label(string value) => SessionChat.Label(value);

        public static string Text(int page)
        {
            var local = Local;
            if (local == null)
                return "Session ended";
            var runner = Runner.Instance;
            var people = DvMpApi.Players;
            int pages = Math.Max(1, (people.Count + PerPage - 1) / PerPage);
            page = Math.Max(0, Math.Min(page, pages - 1));
            var text = new StringBuilder($"Crew  ·  {people.Count} connected");
            if (runner.Client != null && !double.IsNaN(runner.Client.HostClock.LastRoundTrip))
                text.Append($"  ·  {runner.Client.HostClock.LastRoundTrip * 1000:0} ms");
            if (pages > 1)
                text.Append($"  ·  {page + 1}/{pages}");
            bool here = DvMpApi.TryGetPlace(local.PlayerId, out var origin, out _);
            foreach (var player in people.OrderByDescending(p => p.IsLocal).Skip(page * PerPage).Take(PerPage))
            {
                var status = Crew.Read(local, player.Id);
                text.Append($"\n#{player.Id} ").Append(Label(player.Name));
                string sign = CallSigns.Read(local, player.Id);
                if (sign.Length > 0) text.Append($" [{sign}]");
                if (player.IsLocal) text.Append(" (you)");
                if (player.IsHost) text.Append(" (host)");
                text.Append("  ·  ").Append(status.role).Append(status.ready ? "  ·  Ready" : "  ·  Not ready");
                uint duty = Crew.Assignment(local, player.Id);
                TrainCar assigned = null;
                if (duty != 0 && runner.World.TryGetCar(duty, out assigned))
                    text.Append(" on ").Append(Label(assigned.ID));
                if (DvMpApi.TryGetPlace(player.Id, out var position, out var car))
                {
                    if (car != null)
                    {
                        if (duty == 0 || assigned != car) text.Append("  ·  ").Append(Label(car.ID));
                        if (runner.World.TryGetId(car, out uint id) && DrivingHandover.Read(local, id).driver == player.Id)
                            text.Append(" (driver)");
                    }
                    if (here && !player.IsLocal) text.Append($"  ·  {Vector3.Distance(origin, position):0} m");
                }
                var job = CrewJobs.Assignment(local, player.Id);
                if (job != null) text.Append("  ·  ").Append(Label(job));
                int ping = runner.Host?.RoundTripMs(player.Id) ?? -1;
                if (ping >= 0) text.Append($"  ·  {ping} ms");
            }
            return text.ToString();
        }

        internal static string LeadAction(JobLeads.State lead, byte player)
        {
            if (lead == null) return null;
            if (lead.Owner == player) return lead.Offered ? "Cancel offer" : "Offer lead";
            return lead.Offered ? "Accept lead" : null;
        }

        internal static string LeadLabel(JobLeads.State lead) => lead == null ? "" :
            $"  ·  Lead #{lead.Owner}" + (lead.Offered ? " (open)" : "");

        internal static int SheetPages(JobSheet sheet) => sheet == null ? 0 : Math.Max(1, (sheet.Cars.Length + 5) / 6);

        internal static string SheetText(JobSheet sheet, int page)
        {
            if (sheet == null) return "Waiting for job details";
            string limit = sheet.BonusMinutes < 0 ? "No time limit" : $"Bonus target  {sheet.BonusMinutes} min";
            string route = string.IsNullOrWhiteSpace(sheet.Route) ? "Route unknown" : sheet.Route;
            var text = new StringBuilder($"{route}  ·  {limit}  ·  Tasks {sheet.Completed}/{sheet.Total}");
            text.Append($"\nCars {sheet.CarCount}  ·  Consists {sheet.Groups}  ·  Missing {sheet.Missing}");
            if (sheet.Missing > 0) text.Append(" (?)");
            if (sheet.IsContract) text.Append("  ·  Contracts");
            if (sheet.Cars.Length < sheet.CarCount) text.Append($"  ·  {sheet.Cars.Length} listed");
            for (int i = page * 6; i < Math.Min(sheet.Cars.Length, page * 6 + 6); i++)
                text.Append(i % 3 == 0 ? "\n" : "   ").Append(sheet.Cars[i]);
            return text.ToString();
        }

        internal static string VoteText(LocalReplica session, TimeVote vote)
        {
            string kind = vote.Kind == TimeSkipKind.FastTravel ? "Fast travel" : "Time skip";
            double left = Math.Max(0, Math.Ceiling(vote.Deadline - session.HostTime));
            string name = DvMpApi.Players.Where(p => p.Id == vote.Requester).Select(p => Label(p.Name)).FirstOrDefault();
            return $"{kind} requested by #{vote.Requester} {name}\nAdvance time and jobs by {vote.Duration}?\n" +
                $"{vote.Yes}/{vote.Total} agree  ·  {left} s left";
        }

        public static void Open(PauseMenuController menu)
        {
            if (Local != null)
                Runner.Instance.StartCoroutine(Show(menu, Local, ++generation));
        }

        private static IEnumerator Show(PauseMenuController menu, LocalReplica session, int current)
        {
            // Steam hosts can arrive here from the closing invite popup.
            yield return null;
            int page = 0, jobIndex = 0, sheetPage = 0;
            uint sheetToken = 0;
            bool viewingCars = false;
            uint chatJob = 0;
            string chatTarget = "everyone", correction = "";
            var screen = Screen.Roster;
            var call = CrewCallout.Stop;
            uint invite = 0;
            bool Active() => generation == current && menu != null && menu.isActiveAndEnabled && Local == session;
            uint seenVote = 0;
            bool NeedsVote() => TimeVote.Read(session) is TimeVote pending && pending.Token != seenVote &&
                !pending.Approved(session.PlayerId);
            while (Active())
            {
                var manager = menu.popupManager;
                if (manager == null || !manager.CanShowPopup())
                    yield break;
                if (screen != Screen.Chat && NeedsVote())
                {
                    var vote = TimeVote.Read(session);
                    seenVote = vote.Token;
                    PopupClosedByAction? decision = null;
                    var prompt = MenuKit.Choice(VoteText(session, vote), "Approve", "Decline", "Roster", action => decision = action,
                        manager, menu.yesNoCancelPopupPrefab);
                    if (prompt == null) yield break;
                    float nextRefresh = Time.unscaledTime + 0.25f;
                    while (Active() && prompt != null && !decision.HasValue && TimeVote.Read(session)?.Token == seenVote)
                    {
                        if (Time.unscaledTime >= nextRefresh && prompt.labelTMPro != null)
                        {
                            prompt.labelTMPro.text = VoteText(session, TimeVote.Read(session));
                            nextRefresh = Time.unscaledTime + 0.25f;
                        }
                        yield return null;
                    }
                    if (!decision.HasValue && manager != null && prompt != null && manager.ActivePopup == prompt)
                        manager.CloseActivePopup();
                    if (!Active()) yield break;
                    if (TimeVote.Read(session)?.Token == seenVote &&
                        (decision == PopupClosedByAction.Positive || decision == PopupClosedByAction.Negative))
                        TimeVote.Cast(session, seenVote, decision == PopupClosedByAction.Positive);
                    screen = Screen.Roster;
                    yield return null;
                    continue;
                }
                int pages = Pages;
                page = Math.Min(page, pages - 1);
                bool multiple = pages > 1;
                if (!multiple && screen == Screen.Browse) screen = Screen.Roster;
                PopupClosedByAction? answer = null;
                if (screen == Screen.Chat)
                {
                    // Use the pause scene's own input prefab and manager, including on guests.
                    var prefab = menu.GetComponentInChildren<SaveLoadController>(true)?.textInputPopupPrefab;
                    if (prefab == null)
                        prefab = menu.transform.root.GetComponentInChildren<SaveLoadController>(true)?.textInputPopupPrefab;
                    bool submitted = false, settingSign = false;
                    var field = MenuKit.Input($"Message {chatTarget} ({SessionChat.MaxLength} max) or /sign A-1", correction, text =>
                    {
                        if (!Active()) return;
                        if (text.StartsWith("/sign", StringComparison.OrdinalIgnoreCase) &&
                            (text.Length == 5 || char.IsWhiteSpace(text[5])))
                        {
                            settingSign = true;
                            submitted = CallSigns.Set(session, text.Substring(5).Trim());
                            if (!submitted)
                            {
                                correction = text;
                                MenuKit.Toast("Use up to 10 letters A-Z or digits, with optional hyphens between groups.");
                            }
                            return;
                        }
                        if (chatJob != 0 && CrewJobs.Selected(session, session.PlayerId) != chatJob)
                        {
                            MenuKit.Toast("Crew changed. Message not sent.");
                            return;
                        }
                        submitted = chatJob == 0 ? SessionChat.Send(session, text) : SessionChat.SendCrew(session, chatJob, text);
                        if (!submitted)
                            MenuKit.Toast("Message not sent. Use one line without angle brackets or backslashes.");
                    }, manager, prefab);
                    if (field == null)
                    {
                        MenuKit.Toast("Chat input is unavailable.");
                        yield break;
                    }
                    var input = field.GetComponent<PopupTextInputFieldController>()?.field;
                    if (input != null)
                    {
                        input.characterLimit = SessionChat.MaxLength;
                        input.richText = false;
                    }
                    while (Active() && field != null && manager != null && manager.ActivePopup == field)
                        yield return null;
                    if (manager != null && field != null && manager.ActivePopup == field)
                        manager.CloseActivePopup();
                    if (settingSign && !submitted)
                    {
                        yield return null;
                        continue;
                    }
                    correction = "";
                    if (!submitted) yield break;
                    screen = settingSign ? Screen.Roster : Screen.Radio;
                    yield return null;
                    continue;
                }
                var jobs = CrewJobs.List(session);
                if (screen == Screen.Lead)
                    jobIndex = jobs.TakeWhile(entry => entry.token != sheetToken).Count();
                if (screen == Screen.Lead && (jobIndex >= jobs.Count || jobs[jobIndex].token != sheetToken ||
                    CrewJobs.Selected(session, session.PlayerId) != sheetToken)) screen = Screen.Job;
                if (jobs.Count == 0 && (screen == Screen.Duties || screen == Screen.Job))
                    screen = Screen.CrewMenu;
                if (jobIndex >= jobs.Count) jobIndex = 0;
                var job = jobs.Count > 0 ? jobs[jobIndex] : default;
                if (sheetToken != job.token || (screen != Screen.Job && screen != Screen.Lead))
                {
                    sheetPage = 0;
                    viewingCars = false;
                }
                sheetToken = job.token;
                var sheet = JobSheet.Read(session, job.token);
                int sheetPages = SheetPages(sheet);
                if (sheetPage >= sheetPages) sheetPage = 0;
                bool browseJobs = jobs.Count > 1 && !viewingCars;
                bool openSheet = browseJobs && sheetPages > 1;
                bool moreCars = sheetPage + 1 < sheetPages;
                uint assignedJob = CrewJobs.Selected(session, session.PlayerId);
                bool leave = job.token == assignedJob;
                var lead = JobLeads.Read(session, job.token);
                string leadAction = LeadAction(lead, session.PlayerId);
                uint displayedCar = session.Players.RidingCar;
                uint token = DriveToken;
                string drive = DriveAction;
                var driver = DrivingHandover.Read(session, displayedCar).driver;
                bool eligible = driver.HasValue && driver != session.PlayerId && !DrivingHandover.NeedsEngineer(session, displayedCar);
                bool release = eligible && OtherClaim(session, displayedCar);
                bool canAsk = eligible && token == 0;
                bool incoming = token != 0 && driver == session.PlayerId;
                string Body() => screen switch
                {
                    Screen.Audience => $"Send to {chatTarget} or everyone?",
                    Screen.Lead => $"{Label(job.job)}{LeadLabel(lead)}\n" +
                        (leadAction == "Offer lead" ? "Offer this job to your crew for 30 seconds." :
                         leadAction == "Accept lead" ? "Take responsibility for this job? Normal job limits apply." :
                         leadAction == "Cancel offer" ? "The first eligible crew member can accept." : "No handover pending.") +
                        "\nThe booklet stays in place. Leaving the crew keeps your current responsibilities.",
                    Screen.Job => $"Job crew  ·  {Label(job.job)}  ·  " +
                        (browseJobs || sheetPages <= 1 ? $"Job {jobIndex + 1}/{jobs.Count}" : $"Page {sheetPage + 1}/{sheetPages}") +
                        LeadLabel(lead) + "\n" + SheetText(JobSheet.Read(session, job.token), sheetPage),
                    Screen.Driving => drive + "\n\n" + Text(0),
                    Screen.Call => $"Call everyone\n\n{CallLabel(call, invite)}",
                    Screen.Radio => string.IsNullOrEmpty(Runner.Instance.LastChat) ? "Radio  ·  Everyone" : Runner.Instance.LastChat,
                    _ => Text(page)
                };
                var (positive, negative, close) = screen switch
                {
                    Screen.CrewMenu => (jobs.Count > 0 ? "My duties" : "My role", "Driving", "Close"),
                    Screen.Duties => ("My role", "Job crew", "Close"),
                    Screen.Lead => (leadAction ?? "Back", "Leave crew", "Close"),
                    Screen.Job => (openSheet ? "View job" : leave ? "Crew options" : "Join crew",
                        browseJobs ? "Next job" : moreCars ? "More cars" : "Back", "Close"),
                    Screen.Driving => (incoming ? "Accept" : release ? "Release" : canAsk ? "Request" : "OK", incoming ? "Decline" : "Back", "Close"),
                    Screen.Audience => ("Job crew", "Everyone", "Cancel"),
                    Screen.Radio => ("Callouts", "Write message", "Close"),
                    Screen.Call => ("Send", "Next call", "Cancel"),
                    Screen.Role => ("Next role", Ready ? "Not ready" : "Ready", "Cancel"),
                    Screen.Browse => ("Crew", "Next page", "Close"),
                    _ => (multiple ? "Roster" : "Crew", "Radio", "Close")
                };
                var popup = MenuKit.Choice(Body(), positive, negative, close, action => answer = action,
                    menu.popupManager, menu.yesNoCancelPopupPrefab);
                if (popup == null)
                    yield break;
                float refreshAt = Time.unscaledTime + 0.25f;
                bool rebuild = false;
                while (!answer.HasValue && popup != null && Active())
                {
                    if (Time.unscaledTime >= refreshAt)
                    {
                        refreshAt = Time.unscaledTime + 0.25f;
                        if ((screen == Screen.Roster || screen == Screen.Browse) && (NeedsVote() || multiple != (Pages > 1) || page >= Pages))
                        {
                            rebuild = true;
                            break;
                        }
                        if ((screen == Screen.CrewMenu || screen == Screen.Duties || screen == Screen.Job || screen == Screen.Lead) &&
                            (jobs != CrewJobs.List(session) || assignedJob != CrewJobs.Selected(session, session.PlayerId)))
                        {
                            rebuild = true;
                            break;
                        }
                        if ((screen == Screen.Job || screen == Screen.Lead) && lead?.Revision != JobLeads.Read(session, job.token)?.Revision)
                        {
                            rebuild = true;
                            break;
                        }
                        if (screen == Screen.Job && sheetPages != SheetPages(JobSheet.Read(session, job.token)))
                        {
                            rebuild = true;
                            break;
                        }
                        if (screen == Screen.Audience && chatJob != CrewJobs.Selected(session, session.PlayerId))
                        {
                            screen = Screen.Radio;
                            rebuild = true;
                            break;
                        }
                        if (screen == Screen.Driving && (token != DriveToken || drive != DriveAction || displayedCar != session.Players.RidingCar))
                        {
                            rebuild = true;
                            break;
                        }
                        if (popup.labelTMPro != null)
                            popup.labelTMPro.text = Body();
                    }
                    yield return null;
                }
                if (!Active() || !answer.HasValue)
                {
                    if (manager != null && popup != null && manager.ActivePopup == popup)
                        manager.CloseActivePopup();
                    if (!rebuild) yield break;
                    yield return null;
                    continue;
                }
                if (screen == Screen.Driving)
                {
                    if (answer == PopupClosedByAction.Abortion) yield break;
                    if (answer == PopupClosedByAction.Negative && !incoming)
                    {
                        screen = Screen.CrewMenu;
                        yield return null;
                        continue;
                    }
                    if (displayedCar != session.Players.RidingCar || token != DriveToken || drive != DriveAction)
                    {
                        yield return null;
                        continue;
                    }
                    if (answer == PopupClosedByAction.Positive)
                    {
                        Drive(token);
                        yield break;
                    }
                    if (answer != PopupClosedByAction.Negative) yield break;
                    DrivingHandover.Respond(session, displayedCar, token, false);
                    yield break;
                }
                else if (screen == Screen.Lead)
                {
                    if (answer == PopupClosedByAction.Positive && lead?.Revision != JobLeads.Read(session, job.token)?.Revision)
                    {
                        yield return null;
                        continue;
                    }
                    if (answer == PopupClosedByAction.Positive && leadAction == null) screen = Screen.Job;
                    else
                    {
                        if (jobs == CrewJobs.List(session) && CrewJobs.Selected(session, session.PlayerId) == job.token)
                        {
                            if (answer == PopupClosedByAction.Negative) CrewJobs.Join(session, 0);
                            if (answer == PopupClosedByAction.Positive && lead != null)
                                JobLeads.Act(session, job.token, lead.Revision);
                        }
                        yield break;
                    }
                }
                else if (screen == Screen.Job)
                {
                    if (answer == PopupClosedByAction.Positive)
                    {
                        if (openSheet)
                        {
                            viewingCars = true;
                            yield return null;
                            continue;
                        }
                        if (jobs == CrewJobs.List(session) && assignedJob == CrewJobs.Selected(session, session.PlayerId))
                        {
                            if (leave)
                            {
                                screen = Screen.Lead;
                                yield return null;
                                continue;
                            }
                            CrewJobs.Join(session, job.token);
                        }
                        yield break;
                    }
                    if (answer != PopupClosedByAction.Negative) yield break;
                    if (browseJobs) jobIndex = (jobIndex + 1) % jobs.Count;
                    else if (moreCars) sheetPage++;
                    else if (viewingCars)
                    {
                        viewingCars = false;
                        sheetPage = 0;
                    }
                    else screen = Screen.Duties;
                }
                else if (screen == Screen.Duties)
                {
                    if (answer == PopupClosedByAction.Positive) screen = Screen.Role;
                    else if (answer == PopupClosedByAction.Negative) screen = Screen.Job;
                    else yield break;
                }
                else if (screen == Screen.CrewMenu)
                {
                    if (answer == PopupClosedByAction.Positive) screen = jobs.Count > 0 ? Screen.Duties : Screen.Role;
                    else if (answer == PopupClosedByAction.Negative) screen = Screen.Driving;
                    else yield break;
                }
                else if (screen == Screen.Audience)
                {
                    if (answer == PopupClosedByAction.Positive && chatJob != CrewJobs.Selected(session, session.PlayerId))
                    {
                        MenuKit.Toast("Crew changed. Choose a recipient again.");
                        screen = Screen.Radio;
                        yield return null;
                        continue;
                    }
                    if (answer == PopupClosedByAction.Negative)
                    {
                        chatJob = 0;
                        chatTarget = "everyone";
                    }
                    else if (answer != PopupClosedByAction.Positive) yield break;
                    screen = Screen.Chat;
                }
                else if (screen == Screen.Radio)
                {
                    if (answer == PopupClosedByAction.Positive) screen = Screen.Call;
                    else if (answer == PopupClosedByAction.Negative)
                    {
                        chatJob = CrewJobs.Selected(session, session.PlayerId);
                        var name = Label(CrewJobs.Assignment(session, session.PlayerId));
                        chatTarget = chatJob == 0 ? "everyone" : name.Length == 0 ? "your job crew" : "crew " + name;
                        screen = chatJob == 0 ? Screen.Chat : Screen.Audience;
                    }
                    else yield break;
                }
                else if (screen == Screen.Call)
                {
                    if (answer == PopupClosedByAction.Positive)
                    {
                        if (SendCall(call, invite)) yield break;
                        yield return null;
                        continue;
                    }
                    if (answer != PopupClosedByAction.Negative) yield break;
                    call = NextCall(call, ref invite);
                }
                else if (screen == Screen.Role)
                {
                    if (answer == PopupClosedByAction.Positive) NextRole();
                    else if (answer == PopupClosedByAction.Negative) ToggleReady();
                    else yield break;
                    screen = Screen.Roster;
                    page = 0;
                }
                else if (answer == PopupClosedByAction.Positive)
                {
                    if (multiple && screen == Screen.Roster) screen = Screen.Browse;
                    else
                    {
                        page = 0;
                        screen = Screen.CrewMenu;
                    }
                }
                else if (answer == PopupClosedByAction.Negative)
                {
                    if (screen == Screen.Browse) page = (page + 1) % Pages;
                    else screen = Screen.Radio;
                }
                else
                    yield break;
                yield return null;
            }
        }
    }
}
