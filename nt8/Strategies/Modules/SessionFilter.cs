// Módulo puro (sin NinjaTrader.*). Spec: docs/02 §2, §5, §6, §9; docs/03 §1.
// Sintaxis C# 7.3 (lo que compila NT8).
using System;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>
    /// Conversión de horas a ET (America/New_York) y ventanas de sesión de la estrategia.
    /// Toda la lógica de mercado se evalúa en ET; nunca se asume la zona de la PC ni de NT8.
    /// Las horas de vela son de <b>cierre</b> (NT8 marca las velas por tiempo de cierre);
    /// con entrada a mercado en la apertura siguiente, hora de cierre = hora de ejecución.
    /// </summary>
    public sealed class SessionFilter
    {
        /// <summary>Id de Windows de la zona ET (incluye horario de verano).</summary>
        public const string EasternTimeZoneId = "Eastern Standard Time";

        /// <summary>Apertura RTH 09:30 ET (fija, no es parámetro).</summary>
        public static readonly TimeSpan RthOpenEt = new TimeSpan(9, 30, 0);

        private static readonly Lazy<TimeZoneInfo> EasternZone =
            new Lazy<TimeZoneInfo>(() => TimeZoneInfo.FindSystemTimeZoneById(EasternTimeZoneId));

        private readonly TimeSpan _orEndEt;
        private readonly TimeSpan _lastEntryEt;
        private readonly TimeSpan _flatEt;

        /// <param name="orMinutes">ORMinutes (§9), múltiplo de 5 (velas 5 min). Fin del OR = 09:30 + orMinutes.</param>
        /// <param name="lastEntryEt">LastEntryET (§9), hora ET.</param>
        /// <param name="flatEt">FlatET (§9), hora ET.</param>
        public SessionFilter(int orMinutes, TimeSpan lastEntryEt, TimeSpan flatEt)
        {
            if (orMinutes <= 0 || orMinutes % 5 != 0)
                throw new ArgumentOutOfRangeException("orMinutes", orMinutes, "ORMinutes debe ser > 0 y múltiplo de 5.");

            TimeSpan orEnd = RthOpenEt + TimeSpan.FromMinutes(orMinutes);
            if (lastEntryEt < orEnd)
                throw new ArgumentOutOfRangeException("lastEntryEt", lastEntryEt, "LastEntryET debe ser >= fin del OR.");
            if (flatEt <= lastEntryEt || flatEt >= TimeSpan.FromDays(1))
                throw new ArgumentOutOfRangeException("flatEt", flatEt, "FlatET debe ser > LastEntryET y < 24:00.");

            _orEndEt = orEnd;
            _lastEntryEt = lastEntryEt;
            _flatEt = flatEt;
        }

        /// <summary>Zona ET del sistema ("Eastern Standard Time", con DST).</summary>
        public static TimeZoneInfo Eastern
        {
            get { return EasternZone.Value; }
        }

        public TimeSpan OrEndEt { get { return _orEndEt; } }
        public TimeSpan LastEntryEt { get { return _lastEntryEt; } }
        public TimeSpan FlatEt { get { return _flatEt; } }

        /// <summary>
        /// Convierte un instante UTC a hora ET. Exige Kind Utc: un Local o Unspecified (como
        /// <c>Time[0]</c> de NT8, que viene en la zona de NT8) se rechaza; para eso usar <see cref="ToEt"/>.
        /// </summary>
        public static DateTime UtcToEt(DateTime utc)
        {
            if (utc.Kind != DateTimeKind.Utc)
                throw new ArgumentException("Se esperaba un DateTime con Kind Utc; para horas de NT8 usar ToEt(time, zona).", "utc");
            return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(utc, Eastern), DateTimeKind.Unspecified);
        }

        /// <summary>
        /// Convierte una hora ET a UTC (para almacenamiento y bus). Lanza
        /// <see cref="ArgumentException"/> si la hora no existe en ET (salto de primavera).
        /// En la hora repetida de otoño se asume horario estándar (comportamiento de TimeZoneInfo).
        /// </summary>
        public static DateTime EtToUtc(DateTime et)
        {
            DateTime e = DateTime.SpecifyKind(et, DateTimeKind.Unspecified);
            return TimeZoneInfo.ConvertTimeToUtc(e, Eastern);
        }

        /// <summary>
        /// Convierte una hora expresada en <paramref name="sourceZone"/> (p. ej. la zona de NT8,
        /// <c>Core.Globals.GeneralOptions.TimeZoneInfo</c>) a ET. Si Kind es Utc se toma como instante UTC.
        /// </summary>
        public static DateTime ToEt(DateTime time, TimeZoneInfo sourceZone)
        {
            if (sourceZone == null)
                throw new ArgumentNullException("sourceZone");
            if (time.Kind == DateTimeKind.Utc)
                return UtcToEt(time);
            DateTime t = DateTime.SpecifyKind(time, DateTimeKind.Unspecified);
            return DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(t, sourceZone, Eastern), DateTimeKind.Unspecified);
        }

        /// <summary>
        /// La vela 5 min que cierra a <paramref name="barCloseEt"/> forma parte del OR:
        /// cierre en (09:30, fin del OR]. Solo velas cerradas (sin look-ahead).
        /// </summary>
        public bool IsOpeningRangeBar(TimeSpan barCloseEt)
        {
            return barCloseEt > RthOpenEt && barCloseEt <= _orEndEt;
        }

        /// <summary>
        /// La señal de la vela que cierra a <paramref name="barCloseEt"/> está dentro de la ventana
        /// de entrada [fin del OR, LastEntryET], ambos extremos incluidos (docs/02 §10).
        /// No evalúa noticias: ver <see cref="NewsBlock"/>.
        /// </summary>
        public bool IsInEntryWindow(TimeSpan barCloseEt)
        {
            return barCloseEt >= _orEndEt && barCloseEt <= _lastEntryEt;
        }

        /// <summary>Hora ET igual o posterior a FlatET: cerrar posición (docs/02 §6).</summary>
        public bool IsFlatTime(TimeSpan etTimeOfDay)
        {
            return etTimeOfDay >= _flatEt;
        }
    }
}
