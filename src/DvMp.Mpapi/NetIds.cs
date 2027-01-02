using System;
using System.Collections.Generic;
using System.Linq;
using DV.CabControls;
using DV.Customization.Paint;
using DV.Logic.Job;
using DV.Utils;
using DvMp.Api;
using DvMp.Core.Mpapi;
using MPAPI.Types;

namespace DvMp.Mpapi
{
    internal sealed class NetIds
    {
        private readonly Session session;
        private readonly Dictionary<object, uint> localIds = new Dictionary<object, uint>();
        private readonly Dictionary<uint, object> localObjects = new Dictionary<uint, object>();
        private readonly Dictionary<uint, PaintTheme> themes = new Dictionary<uint, PaintTheme>();
        private uint nextLocal = 1;
        private TurntableRailTrack[] turntables;

        public NetIds(Session session)
        {
            this.session = session;
        }

        /// <summary>A new session or single player: made-up IDs and cached tables start over.</summary>
        public void Reset()
        {
            localIds.Clear();
            localObjects.Clear();
            nextLocal = 1;
            turntables = null;
        }

        public bool TryGetNetId<T>(T obj, out ushort netId) where T : class
        {
            netId = 0;
            if (!TryGetNetId(obj, out uint id))
            {
                return false;
            }
            if (MpapiIds.TryNarrow(id, out netId))
            {
                return true;
            }
            session.Notes.Once("narrow " + typeof(T).Name, $"a {typeof(T).Name}'s NetId {id} does not fit MPAPI's 16-bit overload; use the 32-bit one");
            return false;
        }

        // The cast matters: without it this overload calls itself until the stack overflows.
        public bool TryGetObject<T>(ushort netId, out T obj) where T : class => TryGetObject((uint)netId, out obj);

        public bool TryGetNetId<T>(T obj, out uint netId) where T : class
        {
            netId = 0;
            if (obj == null || (obj is UnityEngine.Object u && u == null))
            {
                return false;
            }
            object o = obj;
            var t = typeof(T);
            if (t == typeof(TrainCar))
            {
                return CarId((TrainCar)o, out netId);
            }
            if (t == typeof(Car))
            {
                return SingletonBehaviour<TrainCarRegistry>.Instance.logicCarToTrainCar.TryGetValue((Car)o, out var car) && CarId(car, out netId);
            }
            if (t == typeof(ItemBase))
            {
                return DvMpApi.InSession ? DvMpApi.TryGetItemId((ItemBase)o, out netId) : Local(o, out netId);
            }
            if (t == typeof(Junction))
            {
                return Index(SingletonBehaviour<RailTrackRegistryBase>.Instance.OrderedJunctions, (Junction)o, out netId);
            }
            if (t == typeof(RailTrack))
            {
                return Index(SingletonBehaviour<RailTrackRegistryBase>.Instance.OrderedRailtracks, (RailTrack)o, out netId);
            }
            if (t == typeof(TurntableRailTrack))
            {
                return Index(Turntables(), (TurntableRailTrack)o, out netId);
            }
            if (t == typeof(PaintTheme))
            {
                var theme = (PaintTheme)o;
                netId = MpapiIds.ThemeId(theme.AssetName);
                if (netId != 0 && !themes.ContainsKey(netId))
                {
                    themes[netId] = theme;
                }
                return netId != 0;
            }
            Unmapped(t);
            return false;
        }

        public bool TryGetObject<T>(uint netId, out T obj) where T : class
        {
            obj = null;
            if (netId == 0)
            {
                return false;
            }
            var t = typeof(T);
            object found = null;
            if (t == typeof(TrainCar))
            {
                found = Car(netId);
            }
            else if (t == typeof(Car))
            {
                found = Car(netId)?.logicCar;
            }
            else if (t == typeof(ItemBase))
            {
                if (DvMpApi.InSession)
                {
                    DvMpApi.TryGetItem(netId, out var item);
                    found = item;
                }
                else
                {
                    localObjects.TryGetValue(netId, out found);
                }
            }
            else if (t == typeof(Junction))
            {
                found = At(SingletonBehaviour<RailTrackRegistryBase>.Instance.OrderedJunctions, netId);
            }
            else if (t == typeof(RailTrack))
            {
                found = At(SingletonBehaviour<RailTrackRegistryBase>.Instance.OrderedRailtracks, netId);
            }
            else if (t == typeof(TurntableRailTrack))
            {
                found = At(Turntables(), netId);
            }
            else if (t == typeof(PaintTheme))
            {
                themes.TryGetValue(netId, out var theme);
                found = theme;
            }
            else
            {
                Unmapped(t);
                return false;
            }
            if (found is UnityEngine.Object u && u == null)
            {
                return false;
            }
            obj = found as T;
            return obj != null;
        }

        /// <summary>A theme's ID (<see cref="MpapiIds.ThemeId"/>); 0 for a nameless theme or one whose ID another theme has.</summary>
        public uint RegisterTheme(PaintTheme theme)
        {
            if (theme == null || string.IsNullOrEmpty(theme.AssetName))
            {
                session.Notes.Once("theme nameless", "RegisterPaintTheme with a null theme or no asset name: 0");
                return 0;
            }
            uint id = MpapiIds.ThemeId(theme.AssetName);
            if (themes.TryGetValue(id, out var had) && had != null && had.AssetName != theme.AssetName)
            {
                session.Notes.Once("theme clash " + theme.AssetName, $"paint theme {theme.AssetName} has the ID of {had.AssetName}: not registered");
                return 0;
            }
            themes[id] = theme;
            return id;
        }

        public void UnregisterTheme(PaintTheme theme)
        {
            if (theme != null && !string.IsNullOrEmpty(theme.AssetName))
            {
                themes.Remove(MpapiIds.ThemeId(theme.AssetName));
            }
        }

        private bool CarId(TrainCar car, out uint id)
        {
            id = 0;
            if (car == null)
            {
                return false;
            }
            return DvMpApi.InSession ? DvMpApi.TryGetNetId(car, out id) : Local(car, out id);
        }

        private TrainCar Car(uint id)
        {
            if (DvMpApi.InSession)
            {
                return DvMpApi.TryGetCar(id, out var car) ? car : null;
            }
            return localObjects.TryGetValue(id, out var o) ? o as TrainCar : null;
        }

        /// <summary>An ID for single player, where only this machine sees it.</summary>
        private bool Local(object o, out uint id)
        {
            if (!session.Life.ServerRunning)
            {
                id = 0;
                return false;
            }
            if (!localIds.TryGetValue(o, out id))
            {
                id = nextLocal++;
                localIds[o] = id;
                localObjects[id] = o;
            }
            return true;
        }

        private static bool Index<T>(T[] table, T o, out uint id) where T : class
        {
            int i = table == null ? -1 : Array.IndexOf(table, o);
            id = i < 0 ? 0 : (uint)i + 1;
            return i >= 0;
        }

        private static T At<T>(T[] table, uint id) where T : class => table != null && id >= 1 && id <= table.Length ? table[id - 1] : null;

        /// <summary>Turntables in DvMp's order: by unique ID, ordinal.</summary>
        private TurntableRailTrack[] Turntables()
        {
            if (turntables == null)
            {
                turntables = UnityEngine.Object.FindObjectsOfType<TurntableController>()
                    .Where(c => c.turntable != null)
                    .Select(c => c.turntable)
                    .OrderBy(t => t.uniqueID, StringComparer.Ordinal)
                    .ToArray();
            }
            return turntables;
        }

        private void Unmapped(Type t) =>
            session.Notes.Once("unmapped " + t.FullName, $"no NetIds for {t.FullName} under DvMp (TrainCar, Car, ItemBase, Junction, RailTrack, TurntableRailTrack and PaintTheme have them)");
    }

    /// <summary>
    /// MPAPI's custom task types: a mod's registered <see cref="TaskNetworkData{T}"/> converts its
    /// tasks, as under Multiplayer. DvMp sends jobs as the game's own save data, so it has no
    /// converters for the game's task types and no task NetIds (<c>TaskNetId</c> stays 0);
    /// converting a task with no registered type throws, as Multiplayer does for an unknown one.
    /// </summary>
    internal sealed class Tasks
    {
        private static readonly TaskType[] BaseTypes = { TaskType.Transport, TaskType.Warehouse, TaskType.Sequential, TaskType.Parallel };
        private static readonly Type[] BaseClasses = { typeof(TransportTask), typeof(WarehouseTask), typeof(SequentialTasks), typeof(ParallelTasks) };

        private readonly Notes notes;
        private readonly Dictionary<Type, Func<Task, TaskNetworkData>> byClass = new Dictionary<Type, Func<Task, TaskNetworkData>>();
        private readonly Dictionary<TaskType, Func<TaskNetworkData>> byType = new Dictionary<TaskType, Func<TaskNetworkData>>();

        public Tasks(Notes notes)
        {
            this.notes = notes;
        }

        public bool Register<TTask, TData>(TaskType taskType) where TTask : Task where TData : TaskNetworkData<TData>, new()
        {
            if (byClass.ContainsKey(typeof(TTask)) || byType.ContainsKey(taskType))
            {
                notes.Info($"task type {typeof(TTask)} ({taskType}) is already registered");
                return false;
            }
            byClass[typeof(TTask)] = task => new TData { TaskType = taskType }.FromTask(task);
            byType[taskType] = () => new TData { TaskType = taskType };
            return true;
        }

        public bool Unregister<TTask>(TaskType taskType) where TTask : Task
        {
            if (BaseClasses.Contains(typeof(TTask)) || BaseTypes.Contains(taskType))
            {
                notes.Info($"the game's task type {typeof(TTask)} ({taskType}) cannot be unregistered");
                return false;
            }
            byClass.Remove(typeof(TTask));
            byType.Remove(taskType);
            return true;
        }

        public TaskNetworkData Convert(Task task)
        {
            if (task == null)
            {
                throw new ArgumentNullException(nameof(task));
            }
            if (byClass.TryGetValue(task.GetType(), out var convert))
            {
                notes.Once("task ids", "converted tasks have TaskNetId 0: DvMp has no task NetIds");
                return convert(task);
            }
            Unknown(task.GetType().FullName);
            throw new ArgumentException($"Unknown task type: {task.GetType()}");
        }

        public TaskNetworkData Empty(TaskType taskType)
        {
            if (byType.TryGetValue(taskType, out var make))
            {
                return make();
            }
            Unknown(taskType.ToString());
            throw new ArgumentException($"Unknown task type: {taskType}");
        }

        private void Unknown(string what) =>
            notes.Once("task " + what, $"ConvertTask of {what}: no converter under DvMp, which sends jobs as the game's own save data (only mods' registered task types convert)");
    }
}
