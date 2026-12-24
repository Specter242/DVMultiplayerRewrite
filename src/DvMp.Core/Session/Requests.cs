using System;
using System.Collections.Generic;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    public enum RequestKind : ushort
    {
        TimeSkip = 1,

        /// <summary>Args: <see cref="SwitchArgs"/>. Sets a junction to a branch (absolute, so a retry is harmless).</summary>
        JunctionSwitch = 2,

        /// <summary>Args: one <see cref="Subsystem"/> byte. The host sends that subsystem's full state again.</summary>
        Resync = 3,

        /// <summary>Args: turntable index (ushort). The lease to turn it; refused with the host's angle as the result.</summary>
        TurntableLease = 4,

        /// <summary>Args: livery ID, track index, absolute position, forward (the radio's spawner). The host spawns the car.</summary>
        SpawnCar = 5,

        /// <summary>Args: car NetId (the radio's clear mode). The host clears it, or sends a garage car home.</summary>
        DeleteCar = 6,

        /// <summary>Args: car NetId, track index, absolute position, forward (the radio's rerail mode). The host's owner rerails it.</summary>
        RerailCar = 7,

        /// <summary>Args: job ID (string). The host takes the job for the player (licenses, concurrent jobs, debt).</summary>
        TakeJob = 8,

        /// <summary>Args: job ID. The host judges the job finished from its cars and completes it.</summary>
        CompleteJob = 9,

        /// <summary>Args: job ID. The host abandons the player's job.</summary>
        AbandonJob = 10,

        /// <summary>Args: warehouse track name, bool loading. The host works that warehouse machine's lever.</summary>
        WarehouseLever = 11,

        /// <summary>Args: livery ID, track index, position, forward. The host summons that crew vehicle.</summary>
        SummonCrewVehicle = 12,

        /// <summary>Args: double amount (negative spends). The host adds it to the shared wallet.</summary>
        Money = 13,

        /// <summary>Args: byte <see cref="LicenseKind"/>, string ID. The host acquires it for everyone.</summary>
        License = 14,

        ItemCreate = 15,

        /// <summary>Args: item NetId. The player picked it up; granted to the first.</summary>
        ItemClaim = 16,

        /// <summary>
        /// Args: item NetId, kept. The player's game destroyed it, or (kept) put it in a container,
        /// whose state now holds it.
        /// </summary>
        ItemDestroy = 17,

        /// <summary>Args: item NetId, <see cref="StashedItem"/>. The player put it in their inventory.</summary>
        ItemStash = 18,

        ShopBuy = 19,

        /// <summary>Args: inventory entry key. The player moved that item out of their inventory, but not into the world (into a container).</summary>
        ItemUnstash = 20,

        Customize = 21,

        /// <summary>Args: car NetId, int cargo type (0 unloads). The comms radio's cargo loader (sandbox).</summary>
        LoadCargo = 22,

        ItemLose = 23,
    }

    /// <summary>A player's request to the host; the host answers each with one <see cref="Response"/>.</summary>
    public sealed class Request
    {
        public const int MaxArgs = 64 * 1024;

        public uint Id;
        public RequestKind Kind;
        public byte[] Args = Array.Empty<byte>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.Request);
            w.UInt(Id);
            w.UShort((ushort)Kind);
            w.Blob(Args ?? Array.Empty<byte>());
        }

        public static Request Read(NetReader r) => new Request { Id = r.UInt(), Kind = (RequestKind)r.UShort(), Args = r.Blob(MaxArgs) };
    }

    public sealed class Response
    {
        public uint Id;
        public bool Ok;

        /// <summary>Why the host refused, in words a player can act on; empty when accepted.</summary>
        public string Reason = "";

        public byte[] Result = Array.Empty<byte>();

        public void Write(NetWriter w)
        {
            w.Byte((byte)MsgType.Response);
            w.UInt(Id);
            w.Bool(Ok);
            w.String(Reason ?? "");
            w.Blob(Result ?? Array.Empty<byte>());
        }

        public static Response Read(NetReader r) => new Response { Id = r.UInt(), Ok = r.Bool(), Reason = r.String() ?? "", Result = r.Blob(Request.MaxArgs) };
    }

    /// <summary>A host handler's answer to one request.</summary>
    public struct RequestResult
    {
        public bool Ok;
        public string Reason;
        public byte[] Result;

        public static RequestResult Accept(byte[] result = null) => new RequestResult { Ok = true, Reason = "", Result = result ?? Array.Empty<byte>() };

        public static RequestResult Refuse(string reason) => new RequestResult { Ok = false, Reason = reason ?? "refused", Result = Array.Empty<byte>() };
    }

    public sealed class RequestLedger
    {
        public const int Capacity = 256;

        private readonly Dictionary<uint, Response> answers = new Dictionary<uint, Response>();
        private readonly Queue<uint> order = new Queue<uint>();
        private uint highest;

        public int Count => answers.Count;

        public bool TryGet(uint id, out Response response) => answers.TryGetValue(id, out response);

        public bool IsStale(uint id) => id <= highest && !answers.ContainsKey(id);

        public void Add(Response response)
        {
            if (answers.ContainsKey(response.Id))
            {
                return;
            }
            highest = Math.Max(highest, response.Id);
            answers[response.Id] = response;
            order.Enqueue(response.Id);
            while (order.Count > Capacity)
            {
                answers.Remove(order.Dequeue());
            }
        }
    }

    /// <summary>A player's outstanding requests and the callbacks waiting for their answers.</summary>
    public sealed class RequestClient
    {
        private readonly Action<Channel, byte[]> uplink;
        private readonly ILog log;
        private readonly Dictionary<uint, Action<Response>> pending = new Dictionary<uint, Action<Response>>();
        private uint next;

        public RequestClient(Action<Channel, byte[]> uplink, ILog log)
        {
            this.uplink = uplink;
            this.log = log ?? new NullLog();
        }

        public int Pending => pending.Count;

        /// <summary>Sends a request; <paramref name="done"/> runs once, with the host's answer.</summary>
        public uint Send(RequestKind kind, byte[] args, Action<Response> done)
        {
            var request = new Request { Id = ++next, Kind = kind, Args = args ?? Array.Empty<byte>() };
            pending[request.Id] = done;
            var w = new NetWriter(16 + request.Args.Length);
            request.Write(w);
            uplink(Channel.Reliable, w.ToArray());
            return request.Id;
        }

        internal void OnResponse(Response response)
        {
            if (!pending.TryGetValue(response.Id, out var done))
            {
                log.Info($"response {response.Id} matches no pending request (a retry's second answer?)");
                return;
            }
            pending.Remove(response.Id);
            done?.Invoke(response);
        }
    }
}
