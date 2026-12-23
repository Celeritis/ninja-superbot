// Módulo puro (sin NinjaTrader.*). Contrato: docs/03 §3 (lotes I1, escritura atómica), bus_schema/ 1.2.0.
// Sintaxis C# 7.3 (lo que compila NT8).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>Resultado de una operación del bus. Nunca se lanza una excepción a la estrategia.</summary>
    public struct BusResult
    {
        public bool Ok;
        /// <summary>null si <see cref="Ok"/>. Texto sin rutas ni datos de cuenta (apto para state_detail y Print).</summary>
        public string Error;

        public static BusResult Success
        {
            get { return new BusResult { Ok = true, Error = null }; }
        }

        public static BusResult Failure(string error)
        {
            return new BusResult { Ok = false, Error = error };
        }
    }

    /// <summary>Productor NT → bus.</summary>
    public interface IBusWriter
    {
        /// <summary>Agrega la fila al lote en memoria; no toca disco.</summary>
        BusResult Enqueue(BarRow row);
        BusResult Enqueue(SignalRow row);
        BusResult Enqueue(TradeRow row);

        /// <summary>
        /// Escribe un lote cerrado por mensaje con filas pendientes (<c>&lt;mensaje&gt;_&lt;YYYYMMDDTHHMMSSfffZ&gt;.csv</c>,
        /// tmp → rename, nunca anexa). Si un lote falla, sus filas siguen pendientes para el próximo flush.
        /// </summary>
        BusResult Flush();

        /// <summary>
        /// Escribe ya mismo un lote con esta única señal, sin tocar las filas pendientes. Si falla, la fila se descarta:
        /// la entrada no se envía y no tiene que aparecer después como tomada (docs/02 §5).
        /// </summary>
        BusResult WriteNow(SignalRow row);

        /// <summary>Quedan filas de signals o trades sin escribir en disco.</summary>
        bool HasPendingTradingRows { get; }

        /// <summary>Sobrescribe <c>heartbeat.json</c> (tmp → replace).</summary>
        BusResult WriteHeartbeat(Heartbeat hb);

        /// <summary>Filas pendientes de todos los mensajes.</summary>
        int PendingRows { get; }
    }

    /// <summary>
    /// Implementación sobre el directorio del bus. Thread-safe. No crea el directorio: lo crea el RPA con su ACL
    /// (docs/03 §5); si no existe, cada escritura devuelve error.
    /// </summary>
    public sealed class BusWriter : IBusWriter
    {
        /// <summary>Tope de filas pendientes ante un disco caído (límite de memoria).</summary>
        public const int MaxPendingRows = 50000;

        /// <summary>Parte del tope reservada a signals y trades: bars_1m se rechaza al llegar a MaxPendingRows − ReservedRows.</summary>
        public const int ReservedRows = 10000;

        public const string HeartbeatFileName = "heartbeat.json";
        internal const string TmpSuffix = ".tmp";

        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false, true);

        private readonly string _dir;
        private readonly Func<DateTime> _utcNow;
        private readonly object _lock = new object();
        private readonly List<BarRow> _bars = new List<BarRow>();
        private readonly List<SignalRow> _signals = new List<SignalRow>();
        private readonly List<TradeRow> _trades = new List<TradeRow>();
        private DateTime _lastStamp = DateTime.MinValue;

        /// <param name="busDirectory">Directorio del bus (parámetro BusDirectory; por defecto C:\SuperBot\bus\).</param>
        /// <param name="utcNow">Reloj UTC (inyectable para tests); null ⇒ DateTime.UtcNow.</param>
        public BusWriter(string busDirectory, Func<DateTime> utcNow)
        {
            if (string.IsNullOrWhiteSpace(busDirectory))
                throw new ArgumentException("busDirectory vacío.", "busDirectory");
            _dir = busDirectory;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        public int PendingRows
        {
            get
            {
                lock (_lock)
                {
                    return _bars.Count + _signals.Count + _trades.Count;
                }
            }
        }

        public bool HasPendingTradingRows
        {
            get
            {
                lock (_lock)
                {
                    return _signals.Count + _trades.Count > 0;
                }
            }
        }

        public BusResult WriteNow(SignalRow row)
        {
            if (row == null)
                return BusResult.Failure("signals: fila null.");
            lock (_lock)
            {
                var errors = new List<string>();
                FlushList(new List<SignalRow> { row }, "signals", SignalRow.Header, r => r.ToCsv(), errors);
                return errors.Count == 0 ? BusResult.Success : BusResult.Failure(errors[0]);
            }
        }

        public BusResult Enqueue(BarRow row)
        {
            return Add(_bars, row, "bars_1m", MaxPendingRows - ReservedRows);
        }

        public BusResult Enqueue(SignalRow row)
        {
            return Add(_signals, row, "signals", MaxPendingRows);
        }

        public BusResult Enqueue(TradeRow row)
        {
            return Add(_trades, row, "trades", MaxPendingRows);
        }

        private BusResult Add<T>(List<T> list, T row, string label, int limit) where T : class
        {
            if (row == null)
                return BusResult.Failure(label + ": fila null.");
            lock (_lock)
            {
                if (_bars.Count + _signals.Count + _trades.Count >= limit)
                    return BusResult.Failure(label + ": tope de " + limit.ToString(CultureInfo.InvariantCulture) +
                                             " filas pendientes alcanzado (¿bus sin escritura?).");
                list.Add(row);
                return BusResult.Success;
            }
        }

        public BusResult Flush()
        {
            lock (_lock)
            {
                var errors = new List<string>();
                FlushList(_bars, "bars_1m", BarRow.Header, r => r.ToCsv(), errors);
                FlushList(_signals, "signals", SignalRow.Header, r => r.ToCsv(), errors);
                FlushList(_trades, "trades", TradeRow.Header, r => r.ToCsv(), errors);
                return errors.Count == 0 ? BusResult.Success : BusResult.Failure(string.Join(" ", errors));
            }
        }

        private void FlushList<T>(List<T> rows, string message, string header, Func<T, string> toCsv, List<string> errors)
        {
            if (rows.Count == 0)
                return;
            if (!Directory.Exists(_dir))
            {
                errors.Add(message + ": el directorio del bus no existe.");
                return;
            }

            var sb = new StringBuilder(header.Length + rows.Count * 128);
            sb.Append(header).Append('\n');
            foreach (T r in rows)
                sb.Append(toCsv(r)).Append('\n');
            byte[] content = Utf8NoBom.GetBytes(sb.ToString());

            string finalPath = null;
            string tmpPath = null;
            try
            {
                finalPath = NextBatchPath(message);
                tmpPath = finalPath + TmpSuffix;
                using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(content, 0, content.Length);
                    fs.Flush(true);
                }
                File.Move(tmpPath, finalPath); // falla si el destino existe: nunca se pisa un lote
                rows.Clear();
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                TryDelete(tmpPath);
                errors.Add(message + ": no se pudo escribir el lote (" + ex.GetType().Name + ").");
            }
        }

        /// <summary>
        /// Nombre de lote I1 con sello UTC de milisegundos, estrictamente creciente en el proceso y libre en disco
        /// (si choca, suma 1 ms).
        /// </summary>
        private string NextBatchPath(string message)
        {
            DateTime now = _utcNow();
            if (now.Kind == DateTimeKind.Local) now = now.ToUniversalTime();
            DateTime stamp = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
            if (stamp <= _lastStamp) stamp = _lastStamp.AddMilliseconds(1);
            while (true)
            {
                string path = Path.Combine(_dir, BatchFileName(message, stamp));
                if (!File.Exists(path) && !File.Exists(path + TmpSuffix))
                {
                    _lastStamp = stamp;
                    return path;
                }
                stamp = stamp.AddMilliseconds(1);
            }
        }

        internal static string BatchFileName(string message, DateTime stampUtc)
        {
            return message + "_" + stampUtc.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture) + ".csv";
        }

        public BusResult WriteHeartbeat(Heartbeat hb)
        {
            if (hb == null)
                return BusResult.Failure("heartbeat: null.");
            lock (_lock)
            {
                return WriteAtomic(_dir, HeartbeatFileName, hb.ToJson());
            }
        }

        /// <summary>Sobrescribe un archivo pequeño (tmp → replace). Un solo escritor por archivo.</summary>
        internal static BusResult WriteAtomic(string directory, string fileName, string content)
        {
            string label = Path.GetFileNameWithoutExtension(fileName);
            if (!Directory.Exists(directory))
                return BusResult.Failure(label + ": el directorio no existe.");
            string finalPath = Path.Combine(directory, fileName);
            string tmpPath = finalPath + TmpSuffix;
            try
            {
                byte[] bytes = Utf8NoBom.GetBytes(content);
                using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                if (File.Exists(finalPath))
                    File.Replace(tmpPath, finalPath, null);
                else
                    File.Move(tmpPath, finalPath);
                return BusResult.Success;
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                TryDelete(tmpPath);
                return BusResult.Failure(label + ": no se pudo escribir (" + ex.GetType().Name + ").");
            }
        }

        private static void TryDelete(string path)
        {
            if (path == null) return;
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
