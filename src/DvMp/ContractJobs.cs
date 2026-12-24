using System;
using System.Linq;
using System.Reflection;
using DV.Logic.Job;

namespace DvMp
{
    // Optional Railroad Contracts integration. Ask the same read-only question as
    // ContractPay. A positive answer does not imply an open waybill or a bonus.
    internal sealed class ContractJobs
    {
        private readonly PropertyInfo active, instance;
        private readonly MethodInfo check;
        private readonly bool exemptsJobs;
        private bool warned, observed;

        internal ContractJobs()
        {
            try
            {
                var type = AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name == "Contracts")
                    .Select(a => a.GetType("Contracts.Mod.Runtime.ContractRuntime")).FirstOrDefault(t => t != null);
                if (type == null) return;
                active = type?.GetProperty("Active", BindingFlags.Static | BindingFlags.Public);
                instance = type?.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public);
                var method = type?.GetMethod("IsContractJob", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance,
                    null, new[] { typeof(Job) }, null);
                if (active?.PropertyType != typeof(bool) || !active.CanRead || active.GetIndexParameters().Length != 0 ||
                    instance == null || !instance.CanRead || instance.GetIndexParameters().Length != 0 ||
                    !type.IsAssignableFrom(instance.PropertyType) || method?.ReturnType != typeof(bool))
                {
                    Main.Log.Warn("Contracts job identification unavailable in this version.");
                    return;
                }
                check = method;
                exemptsJobs = type.Assembly.GetType("Contracts.Mod.Runtime.LicenseRules+ContractJobsDontCount") != null;
            }
            catch (Exception e) { Warn(e); }
        }

        // Contracts raises the validator's allowance by the global number of
        // contract jobs. Guest requests run outside its validator prefix.
        internal bool Exempt(Job job) => exemptsJobs && job != null && Includes(job);

        internal bool Includes(Job job)
        {
            if (job == null || check == null || warned) return false;
            try
            {
                if (!(bool)active.GetValue(null)) return false;
                var runtime = instance.GetValue(null);
                if (runtime == null) return false;
                bool result = (bool)check.Invoke(runtime, new object[] { job });
                if (!observed)
                {
                    observed = true;
                    Main.Log.Info($"Contracts job check active for shared sheets ({job.ID}, contract={result})");
                }
                return result;
            }
            catch (Exception e) { Warn(e); return false; }
        }

        private void Warn(Exception error)
        {
            if (warned) return;
            warned = true;
            Main.Log.Warn($"Contracts job identification unavailable: {error.GetBaseException().Message}");
        }
    }
}
