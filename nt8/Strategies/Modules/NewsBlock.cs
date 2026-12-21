// Módulo puro (sin NinjaTrader.*). Spec: docs/02 §1, §3, §5, §9; bus_schema/day_config.schema.json.
// Sintaxis C# 7.3 (lo que compila NT8).
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>Ventana ET semiabierta [Start, End): Start bloquea, End ya permite.</summary>
    public sealed class NewsBlockWindow
    {
        public NewsBlockWindow(TimeSpan start, TimeSpan end)
        {
            if (start < TimeSpan.Zero || end > TimeSpan.FromDays(1) || start >= end)
                throw new ArgumentException("Ventana inválida: se requiere 00:00 <= inicio < fin <= 24:00.");
            Start = start;
            End = end;
        }

        public TimeSpan Start { get; private set; }
        public TimeSpan End { get; private set; }

        public bool Contains(TimeSpan etTimeOfDay)
        {
            return etTimeOfDay >= Start && etTimeOfDay < End;
        }

        public override string ToString()
        {
            return Start.ToString(@"hh\:mm", CultureInfo.InvariantCulture) + "-" +
                   End.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Ventanas ET en las que no se abren nuevas entradas (<c>NewsBlockWindows</c>, docs/02 §3 y §5).
    /// Se evalúa con la hora ET de <b>ejecución</b> de la entrada. Ejemplo con "09:58-10:05":
    /// ejecución 10:00 ⇒ bloqueada; ejecución 10:05 ⇒ permitida.
    /// El bloqueo afecta solo entradas nuevas; no cierra posiciones abiertas.
    /// Formato: <c>HH:mm-HH:mm[;HH:mm-HH:mm…]</c> (parámetro) o lista de <c>HH:mm-HH:mm</c>
    /// (<c>day_config.news_block_windows</c>), sin espacios (mismo patrón que el schema).
    /// Inicio &lt; fin y sin solapamientos; si no, el parseo falla.
    /// Ante un error de parseo el llamador debe tratar el día como no operable (fail-closed).
    /// </summary>
    public sealed class NewsBlock
    {
        // Mismo patrón que bus_schema/day_config.schema.json (news_block_windows.items), con [0-9] y \z para igualar la
        // semántica ECMA-262 del schema (en .NET, \d acepta dígitos Unicode y $ acepta un \n final).
        private static readonly Regex WindowPattern =
            new Regex(@"^([01][0-9]|2[0-3]):([0-5][0-9])-([01][0-9]|2[0-3]):([0-5][0-9])\z", RegexOptions.CultureInvariant);

        private static readonly NewsBlock EmptyInstance = new NewsBlock(new List<NewsBlockWindow>());

        private readonly ReadOnlyCollection<NewsBlockWindow> _windows;

        private NewsBlock(List<NewsBlockWindow> sortedWindows)
        {
            _windows = sortedWindows.AsReadOnly();
        }

        /// <summary>Sin bloqueos (lista vacía).</summary>
        public static NewsBlock None
        {
            get { return EmptyInstance; }
        }

        /// <summary>Ventanas ordenadas por inicio.</summary>
        public IList<NewsBlockWindow> Windows
        {
            get { return _windows; }
        }

        /// <summary>
        /// Parsea el parámetro <c>NewsBlockWindows</c> ("HH:mm-HH:mm[;…]"). Null o vacío ⇒ sin bloqueos.
        /// Lanza <see cref="FormatException"/> si el texto es inválido.
        /// </summary>
        public static NewsBlock Parse(string spec)
        {
            NewsBlock result;
            string error;
            if (!TryParse(spec, out result, out error))
                throw new FormatException(error);
            return result;
        }

        /// <summary>Versión sin excepciones de <see cref="Parse"/>.</summary>
        public static bool TryParse(string spec, out NewsBlock result, out string error)
        {
            if (string.IsNullOrWhiteSpace(spec))
            {
                result = None;
                error = null;
                return true;
            }
            return TryFromList(spec.Split(';'), out result, out error);
        }

        /// <summary>
        /// Construye desde <c>day_config.news_block_windows</c>. Null o lista vacía ⇒ sin bloqueos.
        /// Lanza <see cref="FormatException"/> si algún elemento es inválido.
        /// </summary>
        public static NewsBlock FromList(IEnumerable<string> windows)
        {
            NewsBlock result;
            string error;
            if (!TryFromList(windows, out result, out error))
                throw new FormatException(error);
            return result;
        }

        /// <summary>Versión sin excepciones de <see cref="FromList"/>.</summary>
        public static bool TryFromList(IEnumerable<string> windows, out NewsBlock result, out string error)
        {
            result = null;
            error = null;
            var list = new List<NewsBlockWindow>();

            if (windows != null)
            {
                foreach (string raw in windows)
                {
                    string item = raw ?? string.Empty;
                    Match m = WindowPattern.Match(item);
                    if (!m.Success)
                    {
                        error = "Ventana de noticias con formato inválido: '" + raw + "' (se espera HH:mm-HH:mm).";
                        return false;
                    }

                    var start = new TimeSpan(Int(m.Groups[1]), Int(m.Groups[2]), 0);
                    var end = new TimeSpan(Int(m.Groups[3]), Int(m.Groups[4]), 0);
                    if (start >= end)
                    {
                        error = "Ventana de noticias con inicio >= fin: '" + item + "'.";
                        return false;
                    }
                    list.Add(new NewsBlockWindow(start, end));
                }
            }

            list.Sort((a, b) => a.Start.CompareTo(b.Start));
            for (int i = 1; i < list.Count; i++)
            {
                if (list[i].Start < list[i - 1].End)
                {
                    error = "Ventanas de noticias solapadas: '" + list[i - 1] + "' y '" + list[i] + "'.";
                    return false;
                }
            }

            result = list.Count == 0 ? None : new NewsBlock(list);
            return true;
        }

        /// <summary>True si una entrada ejecutada a esa hora ET cae dentro de alguna ventana.</summary>
        public bool IsBlocked(TimeSpan etExecTimeOfDay)
        {
            for (int i = 0; i < _windows.Count; i++)
            {
                if (_windows[i].Contains(etExecTimeOfDay))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// True si una entrada ejecutada en esa fecha/hora ET cae dentro de alguna ventana.
        /// Exige Kind Unspecified (hora ET de <see cref="SessionFilter"/>); Utc o Local se rechazan.
        /// </summary>
        public bool IsBlocked(DateTime etExecTime)
        {
            if (etExecTime.Kind != DateTimeKind.Unspecified)
                throw new ArgumentException("Se esperaba una hora ET (Kind Unspecified); convertir con SessionFilter.", "etExecTime");
            return IsBlocked(etExecTime.TimeOfDay);
        }

        public override string ToString()
        {
            return string.Join(";", _windows);
        }

        private static int Int(Group g)
        {
            return int.Parse(g.Value, NumberStyles.None, CultureInfo.InvariantCulture);
        }
    }
}
