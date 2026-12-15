using System;
using APIShared.DependencyBootstrap;
using APIShared.Patching;
using MonoMod.Cil;
using MonoMod.Utils;

namespace APIShared.ScriptExtenderFixes
{
    // Compiled into DependencyBootstrap so the Extender can publish its own registrations with corrected callbacks.
    // The feature has no static dependency on the Extender or RedBird assemblies.
    internal static partial class ProjectileEventCorrection
    {
        private const string BulkUnits = "SHCDESE.Detours.BulkUnitDetours";

        private static SafeIlHook constructorHook;

        internal static void Register()
        {
            if (!EarlyPluginActivation.TryRegister("APIShared_Serp", "extender-projectile-event-identity",
                "000shcdese", BeforeExtender, out _, out string reason))
                ProbeTrace.Error("Projectile event correction registration: " + reason);
        }

        private static void BeforeExtender(EarlyPluginActivationContext context)
        {
            var extender = context.LoadedType.Assembly;
            var identity = extender.GetName();
            // No Extender version gate: the registration/callback IL, register options and native spans are
            // checked below, so unchanged later builds are corrected and changed or already fixed ones keep their original.
            if (constructorHook != null || identity.Name != "SHCDESE")
                return;

            var constructors = extender.GetType(BulkUnits)?.GetConstructors();
            if (constructors?.Length != 1)
                return;
            if (!SafeIlHook.TryInstall("APIShared_Serp", "APIShared.Extender.ProjectileEvents", constructors[0], il =>
            {
                if (!RewriteRegistrations(il))
                    throw new InvalidOperationException("Extender projectile registration IL did not match.");
            }, null, out constructorHook, out string reason))
                ProbeTrace.Warning("Projectile event correction unavailable: " + reason);
        }

        private static Delegate SelectCallback(Delegate original, ref object options, int index)
        {
            var site = sites[index];
            try
            {
                // Probe only the managed IL until the callback is identified as the broken implementation.
                using (var copy = new DynamicMethodDefinition(original.Method))
                using (var il = new ILContext(copy.Definition))
                {
                    if (!RewriteCallback(il, site.Event, original.Method))
                        return original;
                    if (!CheckNativeSite(site, original.Method.DeclaringType.Assembly))
                        return original;

                    var replacement = CompileCallback(copy, original);
                    options = WithProjectileRegister(options, site.Event);
                    ProbeTrace.Info(site.Event + ": corrected Extender registration at reference RVA 0x" + site.Rva.ToString("X"));
                    return replacement;
                }
            }
            catch (Exception ex)
            {
                ProbeTrace.Error(site.Event + ": keeping original Extender registration. " + ex);
                return original;
            }
        }

        internal static Delegate CompileCallback(DynamicMethodDefinition copy, Delegate original)
        {
            var replacement = copy.Generate().CreateDelegate(original.GetType(), original.Target);
            System.Runtime.CompilerServices.RuntimeHelpers.PrepareDelegate(replacement);
            return replacement;
        }

        internal static object WithProjectileRegister(object original, string eventName)
        {
            var type = original.GetType();
            var property = type.GetProperty("Registers");
            var maskType = property.PropertyType;
            int registers = Convert.ToInt32(property.GetValue(original));
            int r13 = Convert.ToInt32(Enum.Parse(maskType, "R13"));
            int rbx = Convert.ToInt32(Enum.Parse(maskType, "RBX"));
            if (eventName == "OnUnitTakeProjectileDamageEx" && (registers & rbx) == 0)
                throw new InvalidOperationException("RedBird does not capture the Ex event's damage register.");
            if ((registers & r13) != 0)
                return original;
            var copy = type.GetMethod("<Clone>$").Invoke(original, null);
            property.SetValue(copy, Enum.ToObject(maskType, registers | r13));
            return copy;
        }
    }
}
