#region Using declarations
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using NinjaTrader.Cbi;
#endregion

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>
    /// Cuentas simuladas de la cartera en demo y su límite de caída común (docs/adr/0017). Las estrategias de las tres partes
    /// comparten este estado dentro de NT8 y en un archivo.
    /// </summary>
    internal static class CarteraCuenta
    {
        public const string Playback = "Playback101";
        private static readonly string[] Demo = { "SimCartera1", "SimCartera2", "SimCartera3" };
        private static readonly object Sync = new object();
        private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);
        private static readonly Dictionary<bool, State> States = new Dictionary<bool, State>(); // clave: reproducción
        private static readonly Dictionary<string, object> Owners = new Dictionary<string, object>();

        private sealed class State
        {
            public string Folder;
            public PortfolioGuard Guard;
            public DateTime FailingSince = DateTime.MinValue;
        }

        /// <summary>Cuenta simulada que corresponde a la parte, o la de reproducción.</summary>
        public static bool IsAllowed(Account account, int part)
        {
            if (account == null) return false;
            return account.Name == Playback && account.Provider == Provider.Playback ||
                   account.Name == Demo[part - 1] && account.Provider == Provider.Simulator;
        }

        public static string Folder(string root, bool playback)
        {
            return Path.GetFullPath(playback ? Path.Combine(root, "playback") : root).TrimEnd(Path.DirectorySeparatorChar);
        }

        /// <summary>Una sola estrategia por cuenta e instrumento. Devuelve false si ya hay otra activa.</summary>
        public static bool Claim(string key, object owner, Func<object, bool> isAlive)
        {
            lock (Sync)
            {
                object current;
                if (Owners.TryGetValue(key, out current) && !ReferenceEquals(current, owner) && isAlive(current)) return false;
                Owners[key] = owner;
                return true;
            }
        }

        public static void Release(string key, object owner)
        {
            lock (Sync)
            {
                object current;
                if (key != null && Owners.TryGetValue(key, out current) && ReferenceEquals(current, owner)) Owners.Remove(key);
            }
        }

        /// <summary>
        /// Actualiza el límite y devuelve el motivo para no operar, o null. Una falla pasajera (archivo abierto en otro programa,
        /// cuenta sin valor) se tolera 5 minutos; al arrancar, no.
        /// </summary>
        public static string Check(string folder, bool playback, DateTime utc, bool starting)
        {
            lock (Sync)
            {
                State state;
                if (!States.TryGetValue(playback, out state)) States[playback] = state = new State { Folder = folder };
                if (!string.Equals(state.Folder, folder, StringComparison.OrdinalIgnoreCase))
                    return "todas las partes tienen que usar la misma carpeta de registro: " + state.Folder;

                string failure;
                try { failure = Refresh(state, playback, utc); }
                catch (Exception ex) { failure = "no se pudo controlar el límite de caída: " + ex.Message; }

                PortfolioGuard guard = state.Guard;
                if (guard != null && guard.Status == PortfolioStatus.Paused) return "pausa: la cartera cayó 18% desde su máximo";
                if (guard != null && guard.Status == PortfolioStatus.Discarded) return "descarte: la cartera cayó 23% desde su máximo";
                if (failure == null)
                {
                    state.FailingSince = DateTime.MinValue;
                    return null;
                }
                if (guard == null || !guard.HasReading || starting) return failure;
                if (state.FailingSince == DateTime.MinValue) state.FailingSince = DateTime.UtcNow; // reloj real, también en reproducción
                return DateTime.UtcNow - state.FailingSince >= Tolerance ? failure : null;
            }
        }

        /// <summary>Devuelve la falla, o null.</summary>
        private static string Refresh(State state, bool playback, DateTime utc)
        {
            string file = Path.Combine(state.Folder, "limite.txt");
            if (!Directory.Exists(state.Folder)) return "no se encuentra la carpeta de registro";
            if (!File.Exists(file)) state.Guard = null; // borrado a propósito: empieza de cero
            if (state.Guard == null)
            {
                PortfolioGuard loaded = File.Exists(file) ? PortfolioGuard.Parse(File.ReadAllText(file)) : new PortfolioGuard();
                if (loaded == null) return "el archivo limite.txt está dañado";
                state.Guard = loaded;
            }
            Dictionary<string, double> values = Read(playback);
            if (values == null) return "falta una de las cuentas simuladas de la cartera";
            if (!state.Guard.Update(utc, values)) return "una cuenta de la cartera no tiene un valor válido";
            Daily(state.Folder, state.Guard, utc, values);
            WriteAtomic(file, state.Guard.Serialize());
            return null;
        }

        private static Dictionary<string, double> Read(bool playback)
        {
            string[] names = playback ? new[] { Playback } : Demo;
            var values = new Dictionary<string, double>();
            lock (Account.All)
            {
                foreach (string name in names)
                {
                    Account account = Account.All.FirstOrDefault(a => a.Name == name);
                    if (account == null) return null;
                    values[name] = account.Get(AccountItem.CashValue, Currency.UsDollar) +
                                   account.Get(AccountItem.UnrealizedProfitLoss, Currency.UsDollar);
                }
            }
            return values;
        }

        /// <summary>Un renglón por día, con el primer dato desde las 16:00 ET.</summary>
        private static void Daily(string folder, PortfolioGuard guard, DateTime utc, Dictionary<string, double> values)
        {
            DateTime et = SessionFilter.UtcToEt(utc);
            if (et.TimeOfDay < new TimeSpan(16, 0, 0) || guard.LastDaily >= et.Date) return;
            CultureInfo ci = CultureInfo.InvariantCulture;
            string line = et.ToString("yyyy-MM-dd", ci) + "," + guard.Result.ToString("F2", ci) + "," + guard.Drop.ToString("F5", ci);
            foreach (string name in values.Keys.OrderBy(n => n, StringComparer.Ordinal)) line += "," + values[name].ToString("F2", ci);
            try { File.AppendAllText(Path.Combine(folder, "diario.csv"), line + "\r\n"); }
            catch (IOException) { return; } // abierto en otro programa: se reintenta al minuto siguiente
            guard.LastDaily = et.Date;
        }

        public static void WriteAtomic(string file, string text)
        {
            string tmp = file + ".tmp";
            File.WriteAllText(tmp, text);
            if (File.Exists(file)) File.Replace(tmp, file, null);
            else File.Move(tmp, file);
        }
    }
}
