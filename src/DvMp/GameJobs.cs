using System;
using System.Collections.Generic;
using System.Linq;
using DV.Booklets;
using DV.InventorySystem;
using DV.Logic.Job;
using DV.Printers;
using DV.ThingTypes;
using DV.Utils;
using DvMp.Core.Net;
using DvMp.Core.Session;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

namespace DvMp
{
    public sealed class GameJobs : IJobWorld
    {
        /// <summary>The session's jobs, for the Harmony patches; null outside a session.</summary>
        internal static GameJobs Active;

        /// <summary>The chain the game's loader made last (constructor postfix).</summary>
        private static JobChainController lastCreated;

        /// <summary>Set while this machine loads a chain from the host's data.</summary>
        internal static bool LoadingRemote;

        private readonly bool isHost;
        private readonly Dictionary<uint, JobChainController> byId = new Dictionary<uint, JobChainController>();

        /// <summary>
        /// This player's booklets for a chain whose rebuild the loader refused: the old chain is
        /// taken down already, so the retry gives them the rebuilt job from here.
        /// </summary>
        private readonly Dictionary<uint, List<JobBooklet>> heldBooklets = new Dictionary<uint, List<JobBooklet>>();
        private readonly Dictionary<JobChainController, uint> ids = new Dictionary<JobChainController, uint>();
        private readonly HashSet<JobChainController> dirty = new HashSet<JobChainController>();
        private readonly List<(uint chain, string job)> crewJobs = new List<(uint, string)>();
        private CrewJobs crew;
        private ContractJobs contracts;
        private float nextSheet;
        private readonly HashSet<(uint chain, string job)> failedSheets = new HashSet<(uint, string)>();

        /// <summary>Host: chains whose warehouse task just finished, with the frame; sent once the task states follow.</summary>
        private readonly Dictionary<JobChainController, int> settling = new Dictionary<JobChainController, int>();
        private readonly Dictionary<Job, byte> takers = new Dictionary<Job, byte>();
        private uint nextId = 1;

        public GameJobs(bool isHost)
        {
            this.isHost = isHost;
            Active = this;
            if (isHost)
            {
                foreach (var chain in AllChains())
                {
                    Track(chain);
                    var job = chain.currentJobInChain;
                    if (job != null && job.State == JobState.Available)
                    {
                        job.JobTaken += (j, viaLoad) => Changed(chain);
                    }
                }
                Main.Log.Info($"jobs: {byId.Count} chains in the host's world");
            }
            else
            {
                // The host's save brought its chains along; the host sends them as they are now.
                int n = 0;
                foreach (var chain in AllChains().ToList())
                {
                    TakeDown(chain);
                    n++;
                }
                Main.Log.Info($"jobs: {n} chains from the loaded save taken down; the host's come next");
            }
        }

        public event Action<uint, string> ChainChanged;

        public event Action<uint> ChainRemoved;

        public void Stop()
        {
            crew = null;
            if (Active == this)
            {
                Active = null;
            }
        }

        private static IEnumerable<JobChainController> AllChains() =>
            StationController.allStations.Where(s => s != null && s.ProceduralJobsController != null)
                .SelectMany(s => s.ProceduralJobsController.GetCurrentJobChains()).Distinct();

        private uint Track(JobChainController chain)
        {
            if (!ids.TryGetValue(chain, out var id))
            {
                id = nextId++;
                ids[chain] = id;
                byId[id] = chain;
            }
            return id;
        }

        private static string Serialize(JobChainController chain) =>
            JsonConvert.SerializeObject(chain.GetJobChainSaveData(), JobSaveManager.serializeSettings);

        // The host's side.

        internal void PublishCrewJobsTo(CrewJobs publish)
        {
            crew = publish;
            contracts = new ContractJobs();
            crew.Leads.IsActive = name => CurrentJob(name)?.State == JobState.InProgress;
            crew.Leads.CanAccept = (id, name) => contracts.Exempt(CurrentJob(name)) || CountJobs(id) < SingletonBehaviour<LicenseManager>.Instance.GetNumberOfAllowedConcurrentJobs();
            crew.Leads.Transferred += (name, id) =>
            {
                var job = CurrentJob(name);
                if (job != null) takers[job] = id;
            };
            RefreshCrewJobs();
        }

        private void RefreshCrewJobs()
        {
            crewJobs.Clear();
            foreach (var pair in byId)
            {
                var job = pair.Value.currentJobInChain;
                if (job?.State == JobState.InProgress)
                    crewJobs.Add((pair.Key, job.ID));
            }
            foreach (var job in takers.Keys.Where(j => j.State != JobState.InProgress).ToList()) takers.Remove(job);
            failedSheets.RemoveWhere(key => !crewJobs.Contains(key));
            crew.SetActive(crewJobs);
            nextSheet = 0;
        }

        private static IEnumerable<Task> Steps(IEnumerable<Task> tasks)
        {
            foreach (var task in tasks ?? Enumerable.Empty<Task>())
            {
                if (task == null) continue;
                IEnumerable<Task> nested = task is SequentialTasks s ? SequentialSubtasks(s) :
                    task is ParallelTasks p ? ParallelSubtasks(p) : null;
                if (nested == null) yield return task;
                else foreach (var child in Steps(nested)) yield return child;
            }
        }

        private JobSheet Sheet(JobChainController chain)
        {
            var job = chain.currentJobInChain;
            var sheet = new JobSheet
            {
                IsContract = contracts.Includes(job),
                Route = job.chainData == null ? "" : $"{job.chainData.chainOriginYardId} to {job.chainData.chainDestinationYardId}",
                BonusMinutes = job.TimeLimit > 0 ? Mathf.Max(0, Mathf.CeilToInt((job.TimeLimit - job.GetTimeOnJob()) / 60f)) : -1
            };
            foreach (var step in Steps(job.tasks))
            {
                sheet.Total++;
                if (step.state == TaskState.Done) sheet.Completed++;
            }
            var groups = new HashSet<Trainset>();
            var registry = SingletonBehaviour<TrainCarRegistry>.Instance.logicCarToTrainCar;
            var cars = new List<string>();
            foreach (var car in chain.carsForJobChain ?? new List<Car>())
            {
                if (car == null || !registry.TryGetValue(car, out var live) || live == null)
                {
                    cars.Add("?" + (car?.ID ?? "unknown"));
                    sheet.Missing++;
                }
                else
                {
                    cars.Add(live.ID);
                    if (live.trainset != null) groups.Add(live.trainset);
                }
            }
            sheet.Groups = groups.Count;
            sheet.Cars = cars.ToArray();
            return sheet;
        }

        private bool CrewJobsChanged()
        {
            // A job can end or advance before the chain is destroyed. Check the small
            // active set even on a tick with no chain notifications.
            foreach (var (id, name) in crewJobs)
            {
                if (!byId.TryGetValue(id, out var chain)) return true;
                var job = chain.currentJobInChain;
                if (job?.State != JobState.InProgress || job.ID != name) return true;
            }
            // OnJobGenerated and JobTaken mark new candidates. Warehouse task
            // updates also mark a chain dirty without changing the crew's job.
            foreach (var chain in dirty)
            {
                var job = chain.currentJobInChain;
                if (job?.State == JobState.InProgress && ids.TryGetValue(chain, out var id) &&
                    !crewJobs.Contains((id, job.ID))) return true;
            }
            return false;
        }

        internal void OnGenerated(JobChainController chain, Job job)
        {
            if (!isHost)
            {
                return;
            }
            Track(chain);
            job.JobTaken += (j, viaLoad) => Changed(chain);
            dirty.Add(chain);
        }

        private void Changed(JobChainController chain)
        {
            if (ids.ContainsKey(chain))
            {
                dirty.Add(chain);
            }
        }

        internal void OnDestroyed(JobChainController chain)
        {
            if (!isHost || !ids.TryGetValue(chain, out var id))
            {
                return;
            }
            ids.Remove(chain);
            byId.Remove(id);
            dirty.Remove(chain);
            settling.Remove(chain);
            ChainRemoved?.Invoke(id);
        }

        /// <summary>
        /// Sends the chains that changed. A frame late on purpose: completing a job runs the chain's
        /// handlers and the next job's generation in an order the chain's data depends on.
        /// </summary>
        public void Tick()
        {
            if (!isHost)
            {
                return;
            }
            if (settling.Count > 0)
            {
                foreach (var kv in settling.Where(kv => Time.frameCount > kv.Value + 1).ToList())
                {
                    settling.Remove(kv.Key);
                    Changed(kv.Key);
                }
            }
            if (crew != null && CrewJobsChanged()) RefreshCrewJobs();
            if (crew != null && Time.unscaledTime >= nextSheet)
            {
                nextSheet = Time.unscaledTime + 1;
                foreach (var (id, name) in crewJobs)
                {
                    try
                    {
                        crew.SetSheet(id, name, Sheet(byId[id]));
                        failedSheets.Remove((id, name));
                    }
                    catch (Exception e)
                    {
                        crew.SetSheet(id, name, null);
                        if (failedSheets.Add((id, name)))
                            Main.Log.Warn($"Job sheet unavailable for {name}: {e.Message}");
                    }
                }
            }
            if (dirty.Count == 0)
            {
                return;
            }
            foreach (var chain in dirty.ToList())
            {
                dirty.Remove(chain);
                if (!ids.TryGetValue(chain, out var id))
                {
                    continue;
                }
                string json;
                try
                {
                    json = Serialize(chain);
                }
                catch (Exception e)
                {
                    Main.Log.Warn($"job chain {id}: not sent ({e.GetBaseException().Message})");
                    continue;
                }
                ChainChanged?.Invoke(id, json);
            }
        }

        public IEnumerable<(uint id, string json)> Chains()
        {
            var list = new List<(uint, string)>();
            foreach (var kv in byId.ToList())
            {
                try
                {
                    list.Add((kv.Key, Serialize(kv.Value)));
                }
                catch (Exception e)
                {
                    Main.Log.Warn($"job chain {kv.Key}: left out of the join ({e.GetBaseException().Message})");
                }
            }
            return list;
        }

        /// <summary>
        /// Host: a warehouse machine finished a task (a load, an unload, a platform's boarding).
        /// The chain goes again, so a guest's copy shows the task done and its machine drops it,
        /// once the jobs manager has updated the task states (it does so every frame).
        /// </summary>
        internal void OnWarehouseTaskRemoved(WarehouseTask task)
        {
            if (!isHost || task?.Job == null)
            {
                return;
            }
            var chain = ids.Keys.FirstOrDefault(c => c.currentJobInChain == task.Job);
            if (chain != null)
            {
                settling[chain] = Time.frameCount;
            }
        }

        internal bool FromHost(Job job) => job != null && byId.Values.Any(c => c != null && c.currentJobInChain == job);

        private static StationController StationOf(Job job) =>
            StationController.allStations.FirstOrDefault(s => s.logicStation != null && (s.logicStation.availableJobs.Contains(job) || s.logicStation.takenJobs.Contains(job)));

        private static Job AvailableJob(string jobId) =>
            StationController.allStations.Where(s => s.logicStation != null).SelectMany(s => s.logicStation.availableJobs).FirstOrDefault(j => j.ID == jobId);

        private static Job CurrentJob(string jobId) => SingletonBehaviour<JobsManager>.Instance.currentJobs.FirstOrDefault(j => j.ID == jobId);

        internal int JobSlots(Job job) => contracts.Exempt(job) ? 0 : 1;

        internal int CountJobs(byte id) => SingletonBehaviour<JobsManager>.Instance.currentJobs.Count(job =>
            job.State == JobState.InProgress && (takers.TryGetValue(job, out byte lead) ? lead : HostSession.HostId) == id && !contracts.Exempt(job));

        internal void Disconnected(PlayerInfo player)
        {
            foreach (var job in takers.Where(p => p.Value == player.Id).Select(p => p.Key).ToList()) takers.Remove(job);
        }

        public RequestResult Take(PlayerInfo player, string jobId)
        {
            var job = AvailableJob(jobId);
            if (job == null)
            {
                return RequestResult.Refuse($"job {jobId} is not available any more");
            }
            var licenses = SingletonBehaviour<LicenseManager>.Instance;
            if (!licenses.IsLicensedForJob(JobLicenseType_v2.ToV2List(job.requiredLicenses)))
            {
                return RequestResult.Refuse($"job {jobId} needs a license the host does not have");
            }
            int mine = CountJobs(player.Id);
            if (!contracts.Exempt(job) && mine >= licenses.GetNumberOfAllowedConcurrentJobs())
            {
                return RequestResult.Refuse($"you already have {mine} jobs, the most the licenses allow");
            }
            var station = StationOf(job);
            SingletonBehaviour<JobsManager>.Instance.TakeJob(job);
            if (station != null)
            {
                RemoveOverviews(station, job);
            }
            takers[job] = player.Id;
            Main.Log.Info($"job {jobId} taken by player {player.Id}");
            // The changed chain goes before the answer (the same ordered channel), so the
            // requester's copy shows the job taken when the answer arrives (jobs-2).
            Tick();
            crew?.Leads.SetTaker(jobId, player.Id);
            return RequestResult.Accept();
        }

        public RequestResult Complete(PlayerInfo player, string jobId)
        {
            var job = CurrentJob(jobId);
            if (job?.State != JobState.InProgress)
            {
                return RequestResult.Refuse($"job {jobId} is not in progress");
            }
            var state = SingletonBehaviour<JobsManager>.Instance.TryToCompleteAJob(job);
            if (state != JobState.Completed)
            {
                return RequestResult.Refuse($"job {jobId} is not finished yet");
            }
            takers.Remove(job);
            float wage = job.GetWageForTheJob();
            SingletonBehaviour<Inventory>.Instance.AddMoney(wage);
            Main.Log.Info($"job {jobId} completed by player {player.Id}; {wage:0} paid into the shared wallet");
            Tick();
            var w = new NetWriter();
            w.Double(wage);
            return RequestResult.Accept(w.ToArray());
        }

        public RequestResult Abandon(PlayerInfo player, string jobId)
        {
            var job = CurrentJob(jobId);
            if (job?.State != JobState.InProgress)
            {
                return RequestResult.Refuse($"job {jobId} is not in progress");
            }
            SingletonBehaviour<JobsManager>.Instance.AbandonJob(job);
            takers.Remove(job);
            Main.Log.Info($"job {jobId} abandoned by player {player.Id}");
            Tick();
            return RequestResult.Accept();
        }

        // The guest's side.

        public bool ApplyChain(uint id, string json)
        {
            var data = JsonConvert.DeserializeObject<JobChainSaveData>(json, JobSaveManager.serializeSettings);
            if (data == null)
            {
                throw new InvalidOperationException("no chain data");
            }
            var guids = SingletonBehaviour<IdGenerator>.Instance.carGuidToCar;
            var registry = SingletonBehaviour<TrainCarRegistry>.Instance.logicCarToTrainCar;
            foreach (var guid in data.trainCarGuids)
            {
                if (!string.IsNullOrEmpty(guid) && (!guids.TryGetValue(guid, out var car) || !registry.ContainsKey(car)))
                {
                    return false;
                }
            }
            // This player's booklet for the chain's job stays and is given the rebuilt job.
            List<JobBooklet> booklets = heldBooklets.TryGetValue(id, out var held)
                ? held.Where(b => b != null).ToList()
                : new List<JobBooklet>();
            if (byId.TryGetValue(id, out var old))
            {
                var oldJob = old.currentJobInChain;
                if (oldJob != null)
                {
                    booklets = booklets.Union(JobBooklet.allExistingJobBooklets.Where(b => b != null && b.job == oldJob)).ToList();
                }
                TakeDown(old);
                byId.Remove(id);
                ids.Remove(old);
            }
            lastCreated = null;
            LoadingRemote = true;
            GameObject made;
            try
            {
                made = SingletonBehaviour<JobSaveManager>.Instance.LoadJobChain(data, new List<JobBooklet>());
            }
            catch
            {
                // Thrown (the game's loader or a mod's): the retry gives the booklets the rebuilt job.
                if (booklets.Count > 0)
                {
                    heldBooklets[id] = booklets;
                }
                throw;
            }
            finally
            {
                LoadingRemote = false;
            }
            // The loader (or a mod's, PassengerJobs') says no with null; a chain it began and
            // dropped may still have been constructed, so only the one it returned counts.
            var chain = lastCreated;
            if (made == null || chain == null || chain.jobChainGO != made)
            {
                if (booklets.Count > 0)
                {
                    heldBooklets[id] = booklets;
                }
                throw new InvalidOperationException("the game's loader refused the chain (its log says why)");
            }
            byId[id] = chain;
            ids[chain] = id;
            heldBooklets.Remove(id);
            var job = chain.currentJobInChain;
            foreach (var booklet in booklets)
            {
                if (job != null && job.ID == booklet.job.ID && job.State == JobState.InProgress)
                {
                    Rebind(booklet, job);
                }
                else
                {
                    booklet.DestroyJobBooklet();
                }
            }
            BindWaiting();
            return true;
        }

        public void RemoveChain(uint id)
        {
            if (heldBooklets.TryGetValue(id, out var held))
            {
                heldBooklets.Remove(id);
                foreach (var booklet in held.Where(b => b != null))
                {
                    booklet.DestroyJobBooklet();
                }
            }
            if (byId.TryGetValue(id, out var chain))
            {
                byId.Remove(id);
                ids.Remove(chain);
                var job = chain.currentJobInChain;
                TakeDown(chain);
                foreach (var booklet in JobBooklet.allExistingJobBooklets.Where(b => b != null && b.job == job).ToList())
                {
                    booklet.DestroyJobBooklet();
                }
            }
        }

        private static readonly AccessTools.FieldRef<StationController, List<JobOverview>> Overviews =
            AccessTools.FieldRefAccess<StationController, List<JobOverview>>("spawnedJobOverviews");

        private static readonly AccessTools.FieldRef<StationController, HashSet<Job>> Processed =
            AccessTools.FieldRefAccess<StationController, HashSet<Job>>("processedNewJobs");

        private static readonly AccessTools.FieldRef<JobsManager, List<Job>> AllJobs =
            AccessTools.FieldRefAccess<JobsManager, List<Job>>("allJobs");

        private static readonly AccessTools.FieldRef<IdGenerator, HashSet<string>> JobIds =
            AccessTools.FieldRefAccess<IdGenerator, HashSet<string>>("existingJobIds");

        private static void RemoveOverviews(StationController station, Job job)
        {
            var overviews = Overviews(station);
            foreach (var overview in overviews.Where(o => o != null && o.job == job).ToList())
            {
                overviews.Remove(overview);
                overview.DestroyJobOverview();
            }
            Processed(station).Remove(job);
        }

        /// <summary>
        /// Takes a chain down as if it had never been here: out of its station and the jobs
        /// manager, its job ID free, its overviews gone, its track reservations released. None
        /// of the game's expire or abandon paths run, so no debt or report comes of it.
        /// </summary>
        private static void TakeDown(JobChainController chain)
        {
            var job = chain.currentJobInChain;
            var jobs = SingletonBehaviour<JobsManager>.Instance;
            if (job != null)
            {
                foreach (var station in StationController.allStations.Where(s => s.logicStation != null))
                {
                    station.logicStation.availableJobs.Remove(job);
                    station.logicStation.takenJobs.Remove(job);
                    RemoveOverviews(station, job);
                }
                jobs.currentJobs.Remove(job);
                if (AllJobs(jobs).Contains(job))
                {
                    jobs.UnregisterJob(job);
                }
                var idGenerator = SingletonBehaviour<IdGenerator>.Instance;
                if (JobIds(idGenerator).Contains(job.ID))
                {
                    idGenerator.UnregisterJobId(job.ID);
                }
                // A taken job's warehouse tasks went into the machines when it was taken; the
                // abandon or completion that takes them out never runs here.
                RemoveWarehouseTasks(job);
                PassengerJobsCompat.JobTakenDown(job);
            }
            var registry = SingletonBehaviour<TrainCarRegistry>.Instance.logicCarToTrainCar;
            foreach (var car in chain.carsForJobChain ?? new List<Car>())
            {
                if (car != null && registry.TryGetValue(car, out var trainCar) && trainCar != null)
                {
                    trainCar.UpdateJobIdOnCarPlates(string.Empty);
                }
            }
            foreach (var station in StationController.allStations.Where(s => s.ProceduralJobsController != null))
            {
                if (station.ProceduralJobsController.GetCurrentJobChains().Contains(chain))
                {
                    station.ProceduralJobsController.RemoveJobChainController(chain);
                }
            }
            chain.DestroyChain();
        }

        private static readonly AccessTools.FieldRef<SequentialTasks, LinkedList<Task>> SequentialSubtasks =
            AccessTools.FieldRefAccess<SequentialTasks, LinkedList<Task>>("tasks");

        private static readonly AccessTools.FieldRef<ParallelTasks, List<Task>> ParallelSubtasks =
            AccessTools.FieldRefAccess<ParallelTasks, List<Task>>("tasks");

        private static readonly AccessTools.FieldRef<WarehouseMachine, List<WarehouseTask>> MachineTasks =
            AccessTools.FieldRefAccess<WarehouseMachine, List<WarehouseTask>>("currentTasks");

        /// <summary>A job's warehouse tasks, nested ones included.</summary>
        internal static IEnumerable<WarehouseTask> WarehouseTasks(IEnumerable<Task> tasks)
        {
            foreach (var task in tasks ?? Enumerable.Empty<Task>())
            {
                if (task is WarehouseTask w)
                {
                    yield return w;
                    continue;
                }
                IEnumerable<Task> inner = task is SequentialTasks s ? SequentialSubtasks(s) : task is ParallelTasks p ? ParallelSubtasks(p) : null;
                foreach (var nested in WarehouseTasks(inner))
                {
                    yield return nested;
                }
            }
        }

        /// <summary>The task is in its machine's list: its job is taken and the task not done.</summary>
        internal static bool InMachine(WarehouseTask task) => task.warehouseMachine != null && MachineTasks(task.warehouseMachine).Contains(task);

        private static void RemoveWarehouseTasks(Job job)
        {
            foreach (var task in WarehouseTasks(job.tasks).ToList())
            {
                if (InMachine(task))
                {
                    task.warehouseMachine.RemoveWarehouseTask(task);
                }
            }
        }

        internal static bool Bind(JobBooklet booklet)
        {
            if (booklet == null || booklet.job != null)
            {
                return booklet != null;
            }
            string jobId = booklet.jobIdLoadedData;
            var job = string.IsNullOrEmpty(jobId) ? null : CurrentJob(jobId);
            if (job == null)
            {
                return false;
            }
            booklet.AssignJob(job);
            BookletCreator_Job.Render(booklet.gameObject, new Job_data(job));
            Main.Log.Info($"booklet of {jobId} from another game bound to its job here");
            return true;
        }

        /// <summary>Binds the networked booklets still waiting for their job (its chain just came).</summary>
        internal static void BindWaiting()
        {
            foreach (var booklet in JobBooklet.allExistingJobBooklets.ToList())
            {
                if (booklet != null && booklet.job == null && !string.IsNullOrEmpty(booklet.jobIdLoadedData) && booklet.GetComponent<NetItem>() != null)
                {
                    Bind(booklet);
                }
            }
        }

        private static readonly System.Reflection.MethodInfo BookletJobSetter = AccessTools.PropertySetter(typeof(JobBooklet), nameof(JobBooklet.job)) ?? throw new MissingMethodException("JobBooklet.job");

        private static void Rebind(JobBooklet booklet, Job job)
        {
            BookletJobSetter.Invoke(booklet, new object[] { null });
            booklet.AssignJob(job);
            BookletCreator_Job.Render(booklet.gameObject, new Job_data(job));
        }

        // The Harmony patches.

        [HarmonyPatch(typeof(JobChainController), MethodType.Constructor, typeof(GameObject))]
        private static class ChainMade
        {
            private static void Postfix(JobChainController __instance) => lastCreated = __instance;
        }

        [HarmonyPatch(typeof(JobChainController), "OnJobGenerated")]
        private static class ChainJobGenerated
        {
            private static void Postfix(JobChainController __instance, Job generatedJob) => Active?.OnGenerated(__instance, generatedJob);
        }

        [HarmonyPatch(typeof(WarehouseMachine), nameof(WarehouseMachine.RemoveWarehouseTask))]
        private static class WarehouseTaskDone
        {
            private static void Postfix(WarehouseTask task) => Active?.OnWarehouseTaskRemoved(task);
        }

        [HarmonyPatch(typeof(JobChainController), nameof(JobChainController.DestroyChain))]
        private static class ChainDestroyed
        {
            private static void Prefix(JobChainController __instance) => Active?.OnDestroyed(__instance);
        }

        /// <summary>A host's stations generate and keep jobs for the nearest player, guests included.</summary>
        [HarmonyPatch(typeof(StationJobGenerationRange), nameof(StationJobGenerationRange.PlayerSqrDistanceFromStationCenter), MethodType.Getter)]
        private static class StationsServeEveryPlayer
        {
            private static void Postfix(StationJobGenerationRange __instance, ref float __result)
            {
                var runner = Runner.Instance;
                if (runner?.Host == null || __instance.stationCenterAnchor == null)
                {
                    return;
                }
                var center = __instance.stationCenterAnchor.position;
                foreach (var eye in runner.Players.AvatarEyes())
                {
                    __result = Math.Min(__result, (eye - center).sqrMagnitude);
                }
            }
        }

        /// <summary>A guest's station never expires its copies of the host's jobs; the host does.</summary>
        [HarmonyPatch(typeof(StationController), nameof(StationController.ExpireAllAvailableJobsInStation))]
        private static class GuestNoExpiry
        {
            private static bool Prefix() => !GuestCars.Active;
        }

        [HarmonyPatch(typeof(StationController), nameof(StationController.RegenerateJobs))]
        private static class GuestNoRegeneration
        {
            private static bool Prefix() => !GuestCars.Active;
        }

        /// <summary>A chain loaded from the host's data prints no booklet: the taker's machine has it.</summary>
        [HarmonyPatch(typeof(JobSaveManager), "InitializeCorrespondingJobBooklet")]
        private static class RemoteChainsPrintNoBooklet
        {
            private static bool Prefix() => !LoadingRemote;
        }

        // Only the overview validator's capacity check is per player. Keep the full job
        // collection intact for booklet validation, saving and every other game system.
        internal static int ValidatorCount(List<Job> jobs) =>
            Active != null && Active.isHost && Active.crew != null ? Active.CountJobs(HostSession.HostId) +
                jobs.Count(Active.contracts.Exempt) : jobs.Count;

        /// <summary>A guest hands a job overview to the validator: the host takes the job for it.</summary>
        [HarmonyPatch(typeof(JobValidator), nameof(JobValidator.ProcessJobOverview))]
        private static class GuestTakesThroughHost
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var instructions = code.ToList();
                var jobs = AccessTools.Field(typeof(JobsManager), nameof(JobsManager.currentJobs));
                var count = AccessTools.PropertyGetter(typeof(List<Job>), nameof(List<Job>.Count));
                int matched = 0;
                for (int i = 1; i < instructions.Count; i++)
                {
                    var read = instructions[i];
                    if (!instructions[i - 1].LoadsField(jobs) || !read.Calls(count)) continue;
                    read.opcode = System.Reflection.Emit.OpCodes.Call;
                    read.operand = AccessTools.Method(typeof(GameJobs), nameof(ValidatorCount));
                    matched++;
                }
                if (matched != 1) throw new InvalidOperationException($"Expected one validator job count, found {matched}");
                return instructions;
            }

            private static bool Prefix(JobValidator __instance, JobOverview jobOverview)
            {
                if (!GuestCars.Active || jobOverview?.job == null || jobOverview.job.State != JobState.Available)
                {
                    return true;
                }
                var printer = Traverse.Create(__instance).Field<PrinterController>("bookletPrinter").Value;
                if (printer == null || printer.IsOnCooldown)
                {
                    printer?.PlayErrorSound();
                    return false;
                }
                string jobId = jobOverview.job.ID;
                var local = Runner.Instance?.Local;
                if (local == null)
                {
                    return false;
                }
                var w = new NetWriter();
                w.String(jobId);
                local.Requests.Send(RequestKind.TakeJob, w.ToArray(), response =>
                {
                    if (!response.Ok)
                    {
                        printer?.PlayErrorSound();
                        Runner.Instance?.Notify($"Job {jobId}: {response.Reason}");
                        return;
                    }
                    Runner.Instance?.StartCoroutine(PrintWhenTaken(printer, jobId));
                });
                return false;
            }
        }

        /// <summary>Prints the booklet once this machine's copy of the job shows it taken (the host's chain follows its answer at once).</summary>
        private static System.Collections.IEnumerator PrintWhenTaken(PrinterController printer, string jobId)
        {
            float giveUp = Time.realtimeSinceStartup + 5;
            Job job;
            while ((job = CurrentJob(jobId)) == null && Time.realtimeSinceStartup < giveUp)
            {
                yield return null;
            }
            if (printer == null)
            {
                yield break;
            }
            if (job == null)
            {
                printer.PlayErrorSound();
                Runner.Instance?.Notify($"Job {jobId} was taken, but its booklet could not be printed here.");
                yield break;
            }
            BookletCreator.CreateJobBooklet(job, printer.spawnAnchor.position, printer.spawnAnchor.rotation, WorldMover.OriginShiftParent, addToWorldStorage: true);
            printer.Print();
            Main.Log.Info($"took job {jobId} through the host");
        }

        /// <summary>A guest hands a booklet in: the host judges the job finished from its cars.</summary>
        [HarmonyPatch(typeof(JobValidator), nameof(JobValidator.ValidateJob))]
        private static class GuestCompletesThroughHost
        {
            private static bool Prefix(JobValidator __instance, JobBooklet jobBooklet)
            {
                if (!GuestCars.Active || jobBooklet?.job == null || jobBooklet.job.State != JobState.InProgress)
                {
                    return true;
                }
                var printer = Traverse.Create(__instance).Field<PrinterController>("bookletPrinter").Value;
                if (printer == null || printer.IsOnCooldown)
                {
                    printer?.PlayErrorSound();
                    return false;
                }
                string jobId = jobBooklet.job.ID;
                var local = Runner.Instance?.Local;
                if (local == null)
                {
                    return false;
                }
                var w = new NetWriter();
                w.String(jobId);
                local.Requests.Send(RequestKind.CompleteJob, w.ToArray(), response =>
                {
                    if (!response.Ok)
                    {
                        printer?.PlayErrorSound();
                        Runner.Instance?.Notify($"Job {jobId}: {response.Reason}");
                        return;
                    }
                    printer?.Print();
                    double wage = response.Result != null && response.Result.Length >= 8 ? new NetReader(response.Result).Double() : 0;
                    Runner.Instance?.Notify($"Job {jobId} completed: {wage:0} paid into the shared wallet.");
                    Main.Log.Info($"completed job {jobId} through the host");
                });
                return false;
            }
        }

        /// <summary>
        /// A guest drops a booklet in the abandon bin: the host abandons the job; its chain ends there
        /// and the guest's copy, booklet included, goes with it.
        /// </summary>
        [HarmonyPatch(typeof(JobAbandoner), nameof(JobAbandoner.AbandonJob))]
        private static class GuestAbandonsThroughHost
        {
            private static bool Prefix(JobBooklet jobBooklet)
            {
                if (!GuestCars.Active || jobBooklet?.job == null)
                {
                    return true;
                }
                if (jobBooklet.job.State != JobState.InProgress)
                {
                    return false;
                }
                string jobId = jobBooklet.job.ID;
                var local = Runner.Instance?.Local;
                if (local == null)
                {
                    return false;
                }
                var w = new NetWriter();
                w.String(jobId);
                local.Requests.Send(RequestKind.AbandonJob, w.ToArray(), response =>
                {
                    if (!response.Ok)
                    {
                        Runner.Instance?.Notify($"Job {jobId}: {response.Reason}");
                        return;
                    }
                    Runner.Instance?.Notify($"Job {jobId} abandoned.");
                    Main.Log.Info($"abandoned job {jobId} through the host");
                });
                return false;
            }
        }
    }
}
