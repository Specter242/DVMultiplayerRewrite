using System;
using System.Runtime.CompilerServices;
using DvMp.Core.Net;

namespace DvMp.Core.Session
{
    /// <summary>Read-only host observations. A sheet never creates a payable booklet.</summary>
    public sealed class JobSheet
    {
        public string Route = "";
        public bool IsContract;
        public int BonusMinutes = -1, Completed, Total, Groups, Missing, CarCount;
        public string[] Cars = Array.Empty<string>();
        private uint token;
        private static readonly ConditionalWeakTable<byte[], JobSheet> cache = new();
        internal static string Key(int index) => "DvMp.job.sheet.v2." + index;

        internal byte[] Encode(uint id)
        {
            var w = new NetWriter();
            w.UInt(id);
            w.String(SessionChat.Label(Route));
            w.Int(BonusMinutes);
            w.Int(Completed);
            w.Int(Total);
            w.Int(Groups);
            w.Int(Missing);
            var cars = Cars ?? Array.Empty<string>();
            int listed = Math.Min(cars.Length, 256);
            w.Int(Math.Max(CarCount, cars.Length));
            w.Int(listed);
            for (int i = 0; i < listed; i++) w.String(SessionChat.Label(cars[i]));
            w.Bool(IsContract);
            return w.ToArray();
        }

        private static JobSheet Decode(byte[] data)
        {
            try
            {
                var r = new NetReader(data);
                var sheet = new JobSheet
                {
                    token = r.UInt(), Route = SessionChat.Label(r.String()), BonusMinutes = r.Int(),
                    Completed = r.Int(), Total = r.Int(), Groups = r.Int(), Missing = r.Int(), CarCount = r.Int()
                };
                if (sheet.CarCount < 0 || sheet.Missing < 0 || sheet.Missing > sheet.CarCount ||
                    sheet.Groups < 0 || sheet.Groups > sheet.CarCount || sheet.BonusMinutes < -1 ||
                    sheet.Completed < 0 || sheet.Completed > sheet.Total) return new JobSheet();
                int listed = r.Int();
                if (listed < 0 || listed > Math.Min(sheet.CarCount, 256)) return new JobSheet();
                sheet.Cars = new string[listed];
                for (int i = 0; i < sheet.Cars.Length; i++) sheet.Cars[i] = SessionChat.Label(r.String());
                sheet.IsContract = r.Bool();
                if (r.Remaining == 0) return sheet;
            }
            catch (MalformedMessageException) { }
            return new JobSheet();
        }

        public static JobSheet Read(LocalReplica local, uint token)
        {
            var jobs = CrewJobs.List(local);
            for (int i = 0; i < jobs.Count; i++)
            {
                if (token == 0 || jobs[i].token != token) continue;
                if (!local.Mods.TryGetWorld(Key(i), out var data) || data.Length == 0) return null;
                var sheet = cache.GetValue(data, Decode);
                return sheet.token == token ? sheet : null;
            }
            return null;
        }
    }
}
