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
        private static readonly Dictionary<string, PortfolioGuard> Guards = new Dictionary<string, PortfolioGuard>();
        private static readonly Dictionary<string, DateTime> LastRead = new Dictionary<string, DateTime>();

        /// <summary>Cuenta simulada que corresponde a la parte, o la de reproducción.</summary>
        public static bool IsAllowed(Account account, int part)
        {
            if (account == null) return false;
            return account.Name == Playback || account.Name == Demo[part - 1] && account.Provider == Provider.Simulator;
        }

        public static string Folder(string root, bool playback)
        {
            return playback ? Path.Combine(root, "playback") : root;
        }

        /// <summary>Actualiza el límite, como mucho una vez por minuto. Devuelve el motivo para no operar, o null.</summary>
        public static string Check(string folder, bool playback, DateTime utc)
        {
            lock (Sync)
            {
                try
                {
                    string file = Path.Combine(folder, "limite.txt");
                    PortfolioGuard guard;
                    if (!File.Exists(file)) Guards.Remove(file); // borrado a propósito: empieza de cero
                    if (!Guards.TryGetValue(file, out guard))
                    {
                        guard = File.Exists(file) ? PortfolioGuard.Parse(File.ReadAllText(file)) : new PortfolioGuard();
                        if (guard == null) return "el archivo limite.txt está dañado";
                        Guards[file] = guard;
                        LastRead.Remove(file);
                    }
                    DateTime last;
                    bool recent = LastRead.TryGetValue(file, out last) && utc >= last && utc - last < PortfolioGuard.Confirmation;
                    if (!recent)
                    {
                        Dictionary<string, double> values = Read(playback);
                        if (values == null) return "falta una de las cuentas simuladas de la cartera";
                        if (guard.Update(utc, values))
                        {
                            LastRead[file] = utc;
                            Daily(folder, guard, utc, values);
                            WriteAtomic(file, guard.Serialize());
                        }
                    }
                    if (guard.Status == PortfolioStatus.Paused) return "pausa: la cartera cayó 18% desde su máximo";
                    if (guard.Status == PortfolioStatus.Discarded) return "descarte: la cartera cayó 23% desde su máximo";
                    return null;
                }
                catch (Exception ex)
                {
                    return "no se pudo controlar el límite de caída: " + ex.Message;
                }
            }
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
            File.AppendAllText(Path.Combine(folder, "diario.csv"), line + "\r\n");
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
