using System;
using System.Collections.Generic;
using DvMp.Api;
using DvMp.Core.Session;
using UnityEngine;
using UnityEngine.UI;

namespace DvMp
{
    /// <summary>Discovered by Comms Tablet by assembly and type name. See its GUEST-APPS.md.</summary>
    public static class CommsTabletApp
    {
        public const int Contract = 1;
        public const string Id = "dvmp-session";
        public const string Name = "Session";

        private static readonly Dictionary<int, View> Views = new Dictionary<int, View>();
        private static int nextId;

        public static Texture2D Icon() => null;
        public static bool Available() => DvMpApi.InSession;

        public static int Open(RectTransform region, GameObject tablet, Action invalidate,
            Action<int, Rect, bool> placeSlot, Action<int> hideSlotsFrom, int slotCount, bool vr)
        {
            int id = ++nextId;
            Views.Add(id, new View(region, invalidate, placeSlot, hideSlotsFrom));
            return id;
        }

        // The tablet destroys the region and its children immediately after Close.
        public static void Close(int view) => Views.Remove(view);
        public static void Held(int view, bool held) { }
        public static Rect PressArea(int view) => Rect.zero;
        public static void PressAt(int view, Vector2 canvas) { }

        public static void Shown(int view, bool shown)
        {
            if (!shown && Views.TryGetValue(view, out var screen))
            {
                screen.DisplayedSession = null;
                screen.Page = screen.JobIndex = screen.SheetPage = 0;
                screen.Call = CrewCallout.Stop;
                screen.Invite = 0;
            }
        }

        public static void Update(int view) { if (Views.TryGetValue(view, out var screen)) screen.Refresh(); }
        public static void Draw(int view) { if (Views.TryGetValue(view, out var screen)) screen.Draw(); }

        public static void Pressed(int view, int slot)
        {
            if (!Available() || !Views.TryGetValue(view, out var screen))
            {
                return;
            }
            switch (slot)
            {
                case 8: case 9: screen.PressVote(slot == 8); break;
                case 0: SessionPanel.NextRole(); break;
                case 1: SessionPanel.ToggleReady(); break;
                case 2:
                    if (screen.DisplayedSession == Runner.Instance?.Local)
                        screen.Call = SessionPanel.NextCall(screen.Call, ref screen.Invite);
                    screen.Invalidate();
                    break;
                case 3:
                    if (screen.DisplayedSession != Runner.Instance?.Local || !SessionPanel.SendCall(screen.Call, screen.Invite))
                        screen.Invalidate();
                    break;
                case 4: screen.PressDrive(); break;
                case 6: screen.PressJob(false); break;
                case 7: screen.PressJob(true); break;
                case 5: screen.AdvancePage(); break;
            }
        }

        // A cab mount and a handheld tablet can both have a canvas open.
        private sealed class View
        {
            private static readonly Color32 Cream = new Color32(239, 230, 207, 255);
            private static readonly Color32 Amber = new Color32(224, 191, 106, 255);
            private static readonly Rect[] Buttons =
            {
                new Rect(28, 800, 448, 96),
                new Rect(492, 800, 260, 96),
                new Rect(28, 674, 724, 96),
                new Rect(768, 674, 284, 96),
                new Rect(28, 402, 1024, 96),
                new Rect(768, 800, 284, 96),
                new Rect(28, 576, 594, 78),
                new Rect(638, 576, 414, 78),
                new Rect(28, 294, 500, 88),
                new Rect(552, 294, 500, 88),
            };

            private readonly Action invalidate;
            private readonly Action<int, Rect, bool> placeSlot;
            private readonly Action<int> hideSlotsFrom;
            private readonly Text heading, roster, role, ready, next, selection, latest, drive;
            private readonly Graphic[] pageControls, jobControls, voteControls;
            private readonly Text jobChoice, jobAction;
            private IReadOnlyList<(uint token, string job)> jobs;
            private uint assigned, displayedJob;
            internal int JobIndex;

            internal int SheetPage;
            private JobSheet sheet;
            private JobLeads.State lead;
            private string leadAction;
            private bool showingLead;

            internal void AdvancePage()
            {
                if (DisplayedSession == null || DisplayedSession != Runner.Instance?.Local || Pending() != null) return;
                if (SheetPage > 0 || Page + 1 >= lastPages)
                {
                    if (SheetPage < SessionPanel.SheetPages(sheet)) SheetPage++;
                    else Page = SheetPage = 0;
                }
                else Page++;
                invalidate();
            }

            internal void PressJob(bool apply)
            {
                if (DisplayedSession == null || DisplayedSession != Runner.Instance?.Local ||
                    jobs == null || jobs.Count == 0) return;
                if (jobs != CrewJobs.List(DisplayedSession) ||
                    assigned != CrewJobs.Selected(DisplayedSession, DisplayedSession.PlayerId))
                {
                    invalidate();
                    return;
                }
                if (apply && showingLead)
                {
                    if (leadAction != null && Pending() == null)
                        JobLeads.Act(DisplayedSession, displayedJob, lead.Revision);
                    invalidate();
                }
                else if (apply)
                    CrewJobs.Join(DisplayedSession, assigned == displayedJob ? 0 : displayedJob);
                else if (jobs.Count > 1)
                {
                    SheetPage = 0;
                    JobIndex = (JobIndex + 1) % jobs.Count;
                    invalidate();
                }
            }
            private float refreshAt;
            private string lastText, lastRole;
            private int lastPages;
            private bool lastReady;

            internal int Page;
            internal CrewCallout Call;
            internal uint Invite;
            internal LocalReplica DisplayedSession;
            private uint displayedCar, displayedDriveToken;

            private uint displayedVote;

            private TimeVote Pending()
            {
                var vote = TimeVote.Read(DisplayedSession);
                return vote != null && !vote.Approved(DisplayedSession.PlayerId) ? vote : null;
            }

            internal void PressVote(bool approve)
            {
                if (DisplayedSession != null && DisplayedSession == Runner.Instance?.Local &&
                    displayedVote != 0 && displayedVote == Pending()?.Token)
                    TimeVote.Cast(DisplayedSession, displayedVote, approve);
                else invalidate();
            }

            internal void PressDrive()
            {
                if (DisplayedSession != null && DisplayedSession == Runner.Instance?.Local &&
                    displayedCar == DisplayedSession.Players.RidingCar && drive.text == SessionPanel.DriveAction)
                    SessionPanel.Drive(displayedDriveToken);
            }
            private CrewCallout lastCall;

            internal View(RectTransform region, Action invalidate, Action<int, Rect, bool> placeSlot, Action<int> hideSlotsFrom)
            {
                this.invalidate = invalidate;
                this.placeSlot = placeSlot;
                this.hideSlotsFrom = hideSlotsFrom;

                var font = Resources.GetBuiltinResource<Font>("Arial.ttf");
                T Add<T>(string name, Rect rect, Color color) where T : Graphic
                {
                    var go = new GameObject(name, typeof(RectTransform)) { layer = region.gameObject.layer };
                    var rt = (RectTransform)go.transform;
                    rt.SetParent(region, false);
                    rt.anchorMin = rt.anchorMax = rt.pivot = Vector2.up;
                    rt.anchoredPosition = new Vector2(rect.x, -rect.y);
                    rt.sizeDelta = rect.size;
                    var graphic = go.AddComponent<T>();
                    graphic.raycastTarget = false;
                    graphic.color = color;
                    return graphic;
                }

                Text Label(string name, Rect rect, int size, Color color, TextAnchor anchor)
                {
                    var label = Add<Text>(name, rect, color);
                    label.font = font;
                    label.supportRichText = false;
                    label.fontSize = size;
                    label.alignment = anchor;
                    label.resizeTextForBestFit = true;
                    label.resizeTextMinSize = 26;
                    label.resizeTextMaxSize = size;
                    return label;
                }

                Text Button(string name, Rect rect)
                {
                    Add<Image>(name + " rim", rect, new Color32(90, 74, 51, 255));
                    Add<Image>(name + " plate", new Rect(rect.x + 2, rect.y + 2, rect.width - 4, rect.height - 4),
                        new Color32(50, 44, 37, 255));
                    return Label(name, rect, 34, Cream, TextAnchor.MiddleCenter);
                }

                Add<Image>("Screen", new Rect(0, 0, 1080, 924), new Color32(16, 14, 12, 255));
                heading = Label("Session", new Rect(32, 12, 1016, 82), 42, Amber, TextAnchor.MiddleLeft);
                Add<Image>("Rule", new Rect(28, 98, 1024, 2), new Color32(201, 162, 74, 255));
                roster = Label("Crew", new Rect(32, 124, 1016, 262), 34, Cream, TextAnchor.UpperLeft);
                role = Button("Change role", Buttons[0]);
                ready = Button("Toggle ready", Buttons[1]);
                latest = Label("Last call", new Rect(32, 514, 1016, 136), 34, Amber, TextAnchor.MiddleLeft);
                selection = Button("Next call", Buttons[2]);
                Button("Send call", Buttons[3]).text = "Send to all";
                drive = Button("Drive", Buttons[4]);
                int start = region.childCount;
                Button("Approve time skip", Buttons[8]).text = "Approve";
                Button("Decline time skip", Buttons[9]).text = "Decline";
                voteControls = new Graphic[region.childCount - start];
                for (int i = 0; i < voteControls.Length; i++)
                    voteControls[i] = region.GetChild(start + i).GetComponent<Graphic>();
                start = region.childCount;
                jobChoice = Button("Job", Buttons[6]);
                jobAction = Button("Join job", Buttons[7]);
                jobControls = new Graphic[region.childCount - start];
                for (int i = 0; i < jobControls.Length; i++)
                    jobControls[i] = region.GetChild(start + i).GetComponent<Graphic>();
                start = region.childCount;
                next = Button("Next page", Buttons[5]);
                pageControls = new Graphic[region.childCount - start];
                for (int i = 0; i < pageControls.Length; i++)
                    pageControls[i] = region.GetChild(start + i).GetComponent<Graphic>();
            }

            internal void Invalidate() => invalidate();

            internal void Refresh()
            {
                if (Time.unscaledTime < refreshAt || !Available())
                {
                    return;
                }
                refreshAt = Time.unscaledTime + 0.5f;
                if (lead != JobLeads.Read(DisplayedSession, displayedJob) || sheet != JobSheet.Read(DisplayedSession, displayedJob) || displayedVote != 0 || Pending() != null || lastCall != Call || latest.text != LastCall || lastPages != Math.Max(1, SessionPanel.Pages) || lastRole != SessionPanel.RoleName ||
                    lastReady != SessionPanel.Ready || DisplayedSession != Runner.Instance?.Local ||
                    jobs != CrewJobs.List(DisplayedSession) || assigned != CrewJobs.Selected(DisplayedSession, DisplayedSession?.PlayerId ?? 0) ||
                    displayedCar != DisplayedSession?.Players.RidingCar || displayedDriveToken != SessionPanel.DriveToken ||
                    drive.text != SessionPanel.DriveAction || lastText != SessionPanel.Text(Page))
                {
                    invalidate();
                }
            }

            private static string LastCall => string.IsNullOrEmpty(Runner.Instance?.LastCall)
                ? "No calls yet" : "Last call  ·  " + Runner.Instance.LastCall;

            internal void Draw()
            {
                lastCall = Call;
                latest.text = LastCall;
                selection.text = "Change call  ·  " + SessionPanel.CallLabel(Call, Invite);
                lastPages = Math.Max(1, SessionPanel.Pages);
                Page = Math.Min(Page, lastPages - 1);
                lastText = SessionPanel.Text(Page);
                lastRole = SessionPanel.RoleName;
                lastReady = SessionPanel.Ready;
                // A press must refer to the offer this particular tablet displayed.
                var current = Available() ? Runner.Instance?.Local : null;
                if (current != DisplayedSession) Invite = 0;
                DisplayedSession = current;
                displayedCar = DisplayedSession?.Players.RidingCar ?? 0;
                displayedDriveToken = SessionPanel.DriveToken;
                drive.text = SessionPanel.DriveAction;
                int newline = lastText.IndexOf('\n');
                heading.text = newline < 0 ? lastText : lastText.Substring(0, newline);
                roster.text = newline < 0 ? "" : lastText.Substring(newline + 1).Replace("\n", "\n\n");
                var vote = Pending();
                displayedVote = vote?.Token ?? 0;
                foreach (var graphic in voteControls) graphic.enabled = vote != null;
                roster.rectTransform.sizeDelta = new Vector2(1016, vote == null ? 262 : 156);
                if (vote != null) roster.text = SessionPanel.VoteText(DisplayedSession, vote);
                role.text = "Role  ·  " + lastRole;
                ready.text = lastReady ? "Ready" : "Not ready";
                ready.color = lastReady ? Amber : Cream;
                jobs = CrewJobs.List(DisplayedSession);
                assigned = CrewJobs.Selected(DisplayedSession, DisplayedSession?.PlayerId ?? 0);
                bool active = jobs.Count != 0;
                latest.rectTransform.sizeDelta = new Vector2(1016, active ? 54 : 136);
                foreach (var graphic in jobControls) graphic.enabled = active;
                if (active)
                {
                    if (JobIndex >= jobs.Count) JobIndex = 0;
                    var choice = jobs[JobIndex];
                    if (choice.token != displayedJob) SheetPage = 0;
                    displayedJob = choice.token;
                    jobChoice.text = (jobs.Count > 1 ? "Next job  ·  " : "Job  ·  ") + SessionPanel.Label(choice.job);
                    jobAction.text = assigned == displayedJob ? "Leave crew" : "Join crew";
                }
                else displayedJob = 0;
                lead = JobLeads.Read(DisplayedSession, displayedJob);
                leadAction = null;
                showingLead = false;
                sheet = JobSheet.Read(DisplayedSession, displayedJob);
                int pages = SessionPanel.SheetPages(sheet);
                if (SheetPage > pages) SheetPage = 0;
                bool paging = vote == null && (lastPages > 1 || pages > 0);
                foreach (var graphic in pageControls) graphic.enabled = paging;
                next.text = Page + 1 < lastPages && SheetPage == 0 ? "Next crew" : pages > 0 ? "Job sheet" : "First crew";
                if (vote == null && SheetPage > 0)
                {
                    heading.text = $"Job sheet  ·  {SessionPanel.Label(jobs[JobIndex].job)}  ·  {SheetPage}/{pages}";
                    heading.text += SessionPanel.LeadLabel(lead);
                    if (assigned == displayedJob)
                    {
                        showingLead = true;
                        leadAction = SessionPanel.LeadAction(lead, DisplayedSession.PlayerId);
                        jobAction.text = leadAction ?? "On crew";
                    }
                    roster.text = SessionPanel.SheetText(sheet, SheetPage - 1);
                    next.text = SheetPage < pages ? "More cars" : "Roster";
                }
                int count = vote != null ? 10 : active ? 8 : lastPages > 1 ? 6 : 5;
                for (int i = 0; i < count; i++)
                {
                    bool enabled = i == 5 ? paging : (i != 6 && i != 7) || active;
                    if (i == 7 && showingLead && leadAction == null) enabled = false;
                    placeSlot(i, Buttons[i], enabled);
                }
                hideSlotsFrom(count);
            }
        }
    }
}
