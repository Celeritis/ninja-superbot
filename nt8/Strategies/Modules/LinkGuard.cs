// Módulo puro (sin NinjaTrader.*). Spec: docs/02 §7.1, docs/adr/0011 y 0014.
// Sintaxis C# 7.3 (lo que compila NT8).
using System;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>Estado del enlace (docs/02 §7.1), independiente de la máquina de §8.</summary>
    public enum LinkPhase { Cut, Verifying, Ok }

    /// <summary>Signo que disparó el corte.</summary>
    public enum CutCause { Startup, Orders, Prices, MuteFeed, Frozen }

    /// <summary>Constantes provisionales de docs/02 §7.1. Cambiarlas requiere aprobación.</summary>
    public static class LinkLimits
    {
        /// <summary>Sin vela 1m en RTH ⇒ feed mudo.</summary>
        public static readonly TimeSpan MuteFeed = TimeSpan.FromSeconds(90);
        /// <summary>Sin que corra el temporizador ⇒ proceso o VM congelados.</summary>
        public static readonly TimeSpan Frozen = TimeSpan.FromSeconds(30);
        /// <summary>Enlace estable antes de comprobar la cuenta o volver a OK.</summary>
        public static readonly TimeSpan Stable = TimeSpan.FromSeconds(15);
        /// <summary>Espera entre pedidos de velas.</summary>
        public static readonly TimeSpan BarsRetry = TimeSpan.FromSeconds(10);
        /// <summary>Plazo de la comprobación de cuenta y órdenes.</summary>
        public static readonly TimeSpan AccountDeadline = TimeSpan.FromSeconds(60);
        /// <summary>Cortes en la ventana de entrada que bloquean el día.</summary>
        public const int MaxCuts = 3;
    }

    /// <summary>Lectura del enlace en un ciclo del temporizador.</summary>
    public struct LinkSample
    {
        /// <summary>Reloj de la PC (Kind Utc).</summary>
        public DateTime NowUtc;
        public LinkState Orders;
        public LinkState Prices;
        /// <summary>Momento en que llegó la última vela 1m en tiempo real (UTC), o null.</summary>
        public DateTime? LastBarUtc;
        /// <summary>Momento en que llegó el último tick en tiempo real (UTC), o null.</summary>
        public DateTime? LastTickUtc;
        /// <summary>
        /// Apertura RTH (UTC) si el mercado está ahora en RTH según el calendario de la plantilla de sesión; null fuera
        /// de RTH, feriado o después de un cierre temprano.
        /// </summary>
        public DateTime? RthOpenUtc;
    }

    /// <summary>
    /// Lleva el estado del enlace. No envía órdenes ni consulta la cuenta: el llamador hace las comprobaciones cuando
    /// <see cref="CanCheckAccount"/> lo permite e informa el resultado. No es thread-safe (hilo de la estrategia).
    /// </summary>
    public sealed class LinkGuard
    {
        private readonly TimeSpan _lastEntryEt;

        private bool _started;
        private LinkPhase _phase = LinkPhase.Cut;
        private DateTime _lastUtc;
        private DateTime _okSinceUtc;
        private DateTime _cutStartUtc;
        private DateTime _gapStartUtc;
        private DateTime _tickFloorUtc;
        private DateTime? _staleTickUtc;
        private DateTime? _staleBarUtc;
        private DateTime? _linkBackUtc;
        private CutCause _cause = CutCause.Startup;
        private bool _ordersWereDown;
        private bool _anyDown;          // en este corte cayeron órdenes o precios
        private bool _linkReturned;     // y después volvieron los dos: otra caída es otro incidente
        private DateTime? _ordersStableSince;
        private DateTime? _linkStableSince;
        private DateTime? _ordersBackUtc;
        private bool _accountOk;
        private bool _barsOk;
        private DateTime _countDateEt = DateTime.MinValue;
        private int _cuts;
        private int _cutId;

        /// <param name="lastEntryEt">LastEntryET (§9): fin de la ventana en la que se cuentan los cortes.</param>
        public LinkGuard(TimeSpan lastEntryEt)
        {
            _lastEntryEt = lastEntryEt;
        }

        public LinkPhase Phase { get { return _phase; } }
        public CutCause Cause { get { return _cause; } }
        /// <summary>Cambia con cada corte nuevo, también si empieza antes de volver a OK.</summary>
        public int CutId { get { return _cutId; } }
        /// <summary>Inicio (UTC) del corte en curso o del último.</summary>
        public DateTime CutStartUtc { get { return _cutStartUtc; } }
        /// <summary>Último rearme (UTC). Una señal cerrada antes o en ese instante no se opera.</summary>
        public DateTime OkSinceUtc { get { return _okSinceUtc; } }
        /// <summary>
        /// Desde cuándo pueden faltar o ser falsas las velas (UTC): la última señal de vida antes del corte
        /// (en RTH, la última vela 1m recibida). Suele ser anterior a <see cref="CutStartUtc"/>.
        /// </summary>
        public DateTime GapStartUtc { get { return _gapStartUtc; } }
        /// <summary>Vuelta de los datos (UTC), o null si todavía no volvieron.</summary>
        public DateTime? LinkBackUtc { get { return _linkBackUtc; } }
        /// <summary>El enlace de órdenes cayó durante este corte (en vivo no se retoma el trade, docs/02 §7.1).</summary>
        public bool OrdersWereDown { get { return _ordersWereDown; } }
        public bool AccountVerified { get { return _accountOk; } }
        public bool BarsVerified { get { return _barsOk; } }
        /// <summary>
        /// Cortes iniciados hoy (ET) entre 09:30 y LastEntryET. El CORTE inicial no cuenta; precios y órdenes que caen en
        /// el mismo incidente cuentan una vez.
        /// </summary>
        public int CutsToday { get { return _cuts; } }
        /// <summary>Tercer corte del día: bloquear (con un trade retomado, al quedar plano).</summary>
        public bool CutLimitReached { get { return _cuts >= LinkLimits.MaxCuts; } }

        /// <summary>El enlace de órdenes lleva 15 s estable: se puede consultar la cuenta, aunque no haya precios.</summary>
        public bool CanCheckAccount
        {
            get { return _ordersStableSince.HasValue && _lastUtc - _ordersStableSince.Value >= LinkLimits.Stable; }
        }

        /// <summary>
        /// Venció el plazo de cuenta y órdenes. Bloquea solo con posición o entrada sin confirmar en el motor; plano y sin
        /// entradas pendientes, se sigue verificando (docs/02 §7.1).
        /// </summary>
        public bool AccountDeadlineExpired
        {
            get
            {
                return _phase != LinkPhase.Ok && !_accountOk && _ordersBackUtc.HasValue &&
                       _lastUtc - _ordersBackUtc.Value >= LinkLimits.AccountDeadline;
            }
        }

        /// <summary>Evalúa los signos. Llamar en cada ciclo del temporizador y justo antes de enviar una entrada.</summary>
        /// <returns>La fase resultante.</returns>
        public LinkPhase Update(LinkSample s)
        {
            if (s.NowUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("NowUtc debe ser Kind Utc.", "s");

            // Reloj hacia atrás = salto de hora de la PC: se trata igual que un congelamiento.
            bool frozen = _started && (s.NowUtc - _lastUtc > LinkLimits.Frozen || s.NowUtc < _lastUtc);
            DateTime nowEt = SessionFilter.UtcToEt(s.NowUtc);
            if (nowEt.Date != _countDateEt)
            {
                _countDateEt = nowEt.Date;
                _cuts = 0;
            }

            bool orders = s.Orders == LinkState.Connected;
            bool prices = s.Prices == LinkState.Connected;
            // Una marca en el futuro es anterior a un salto de reloj hacia atrás: no prueba nada, tampoco cuando el reloj
            // la alcance.
            if (s.LastTickUtc > s.NowUtc) _staleTickUtc = s.LastTickUtc;
            if (s.LastBarUtc > s.NowUtc) _staleBarUtc = s.LastBarUtc;
            if (_staleTickUtc.HasValue && s.LastTickUtc == _staleTickUtc) s.LastTickUtc = null;
            if (_staleBarUtc.HasValue && s.LastBarUtc == _staleBarUtc) s.LastBarUtc = null;

            if (!_started)
            {
                _started = true;
                BeginCut(s.NowUtc, CutCause.Startup, s.NowUtc);
            }
            else if (_phase == LinkPhase.Ok)
            {
                CutCause? sign = Sign(s, orders, prices, frozen);
                if (sign.HasValue)
                {
                    BeginCut(s.NowUtc, sign.Value, GapStart(s));
                    Count(nowEt);
                }
            }
            else if (!orders && _accountOk)
            {
                // Con cuenta y órdenes ya comprobadas, otra caída de órdenes es un corte nuevo, con plazo nuevo.
                // Suma solo si el enlace había vuelto entero: NT8 informa la caída de precios ~2 s antes que la de órdenes.
                bool newIncident = _linkReturned;
                BeginCut(s.NowUtc, CutCause.Orders, _gapStartUtc); // las velas del corte previo siguen sin confirmar
                if (newIncident) Count(nowEt);
            }

            if (frozen)
            {
                // Nada de lo observado antes de la pausa prueba estabilidad ahora.
                _ordersStableSince = null;
                _linkStableSince = null;
                _linkBackUtc = null;
                _tickFloorUtc = s.NowUtc;
                // Si la cuenta ya estaba comprobada, el plazo se había cumplido: hay que repetirla con un plazo nuevo.
                if (_accountOk) _ordersBackUtc = null;
                if (s.NowUtc < _lastUtc)
                {
                    // Las marcas propias se corren con el reloj para no quedar en el futuro.
                    if (_ordersBackUtc.HasValue) _ordersBackUtc = _ordersBackUtc.Value + (s.NowUtc - _lastUtc);
                    if (_cutStartUtc > s.NowUtc) _cutStartUtc = s.NowUtc;
                    if (_gapStartUtc > s.NowUtc) _gapStartUtc = s.NowUtc;
                }
                _accountOk = false;
                _barsOk = false;
            }

            if (orders)
            {
                if (!_ordersStableSince.HasValue) _ordersStableSince = s.NowUtc;
                if (_phase != LinkPhase.Ok && !_ordersBackUtc.HasValue) _ordersBackUtc = s.NowUtc;
            }
            else
            {
                _ordersStableSince = null;
                // Primera caída de órdenes del corte: el plazo corre desde que vuelvan, no desde antes.
                if (!_ordersWereDown) _ordersBackUtc = null;
                _ordersWereDown = true;
            }

            if (!orders || !prices) _anyDown = true;
            else if (_anyDown) _linkReturned = true;

            if (orders && prices)
            {
                if (!_linkStableSince.HasValue) _linkStableSince = s.NowUtc;
            }
            else
            {
                _linkStableSince = null;
                _linkBackUtc = null;
                _barsOk = false; // las velas recuperadas ya no llegan hasta ahora
            }

            _lastUtc = s.NowUtc;
            if (_phase == LinkPhase.Ok) return _phase;

            if (_linkBackUtc.HasValue && s.RthOpenUtc.HasValue && IsMute(s, _linkBackUtc.Value))
            {
                // Los datos volvieron y enmudecieron antes del OK: lo recuperado ya no llega hasta ahora.
                _barsOk = false;
                _linkBackUtc = null;
                _tickFloorUtc = s.NowUtc;
            }

            // En RTH, "Connected" no alcanza: hace falta un tick de esta reconexión y posterior al corte (feed mudo).
            bool ticks = !s.RthOpenUtc.HasValue ||
                         (s.LastTickUtc.HasValue && _linkStableSince.HasValue && s.LastTickUtc.Value > _tickFloorUtc &&
                          s.LastTickUtc.Value >= _linkStableSince.Value);
            if (_linkStableSince.HasValue && ticks && !_linkBackUtc.HasValue)
                _linkBackUtc = s.RthOpenUtc.HasValue ? s.LastTickUtc.Value : s.NowUtc;

            _phase = CanCheckAccount ? LinkPhase.Verifying : LinkPhase.Cut;
            if (_accountOk && _barsOk && ticks && _linkStableSince.HasValue &&
                s.NowUtc - _linkStableSince.Value >= LinkLimits.Stable)
            {
                _phase = LinkPhase.Ok;
                _okSinceUtc = s.NowUtc;
            }
            return _phase;
        }

        /// <summary>La cuenta y las órdenes coinciden con el motor (pasos 1 y 2). El cambio de fase llega con Update.</summary>
        public void AccountPassed()
        {
            if (_phase != LinkPhase.Ok && CanCheckAccount) _accountOk = true;
        }

        /// <summary>
        /// Una lectura posterior ya no confirma la cuenta (docs/02 §7.1: los pasos 1 y 2 se repiten en cada ciclo). No se
        /// vuelve a OK hasta comprobarla otra vez, con un plazo nuevo: el anterior se había cumplido.
        /// </summary>
        public void AccountRevoked()
        {
            if (_phase == LinkPhase.Ok || !_accountOk) return;
            _accountOk = false;
            _ordersBackUtc = _lastUtc;
        }

        /// <summary>
        /// Las velas están completas hasta el último minuto cerrado a la hora del pedido (paso 3). Se ignora si el pedido
        /// es anterior al cierre del minuto en que volvieron los datos: esa vela llegó incompleta y hay que volver a
        /// pedirla una vez cerrada.
        /// </summary>
        /// <returns>true si se aceptó.</returns>
        public bool BarsPassed(DateTime requestUtc)
        {
            if (_phase == LinkPhase.Ok || !_linkBackUtc.HasValue) return false;
            long min = TimeSpan.TicksPerMinute;
            long backMinuteClose = (_linkBackUtc.Value.Ticks / min + 1) * min;
            if (requestUtc.Ticks < backMinuteClose || requestUtc > _lastUtc) return false; // futuro = reloj corregido
            _barsOk = true;
            return true;
        }

        /// <summary>
        /// Una entrada se puede enviar: enlace en OK con la lectura del momento y señal cerrada hace no más de 30 s. Si la
        /// señal es vieja, el proceso estuvo congelado: pasa a CORTE.
        /// </summary>
        public bool AllowEntry(LinkSample s, DateTime signalCloseUtc)
        {
            if (Update(s) != LinkPhase.Ok || CutLimitReached) return false;
            // Señal cerrada durante el corte o la verificación: no se persigue.
            if (signalCloseUtc <= _okSinceUtc) return false;
            if (s.NowUtc - signalCloseUtc <= LinkLimits.Frozen) return true;
            BeginCut(s.NowUtc, CutCause.Frozen, GapStart(s) < signalCloseUtc ? GapStart(s) : signalCloseUtc);
            Count(SessionFilter.UtcToEt(s.NowUtc));
            _ordersStableSince = s.NowUtc;
            _linkStableSince = s.NowUtc;
            _ordersBackUtc = s.NowUtc;
            return false;
        }

        private CutCause? Sign(LinkSample s, bool orders, bool prices, bool frozen)
        {
            if (!orders) return CutCause.Orders;
            if (!prices) return CutCause.Prices;
            if (frozen) return CutCause.Frozen;
            if (s.RthOpenUtc.HasValue && IsMute(s, _okSinceUtc)) return CutCause.MuteFeed;
            return null;
        }

        /// <summary>Más de 90 s sin vela 1m desde lo último que ocurra: la apertura, la vuelta del enlace o una vela.</summary>
        private static bool IsMute(LinkSample s, DateTime backUtc)
        {
            DateTime since = s.RthOpenUtc.Value;
            if (backUtc > since) since = backUtc;
            if (s.LastBarUtc.HasValue && s.LastBarUtc.Value > since) since = s.LastBarUtc.Value;
            return s.NowUtc - since > LinkLimits.MuteFeed;
        }

        /// <summary>Lo más viejo entre el ciclo anterior y, en RTH, la última vela: vale para signos simultáneos.</summary>
        private DateTime GapStart(LinkSample s)
        {
            DateTime gap = _lastUtc < s.NowUtc ? _lastUtc : s.NowUtc;
            if (s.RthOpenUtc.HasValue)
            {
                DateTime bar = s.LastBarUtc ?? s.RthOpenUtc.Value;
                if (bar < gap) gap = bar;
            }
            return gap;
        }

        private void BeginCut(DateTime nowUtc, CutCause cause, DateTime gapStartUtc)
        {
            _phase = LinkPhase.Cut;
            _cutId++;
            _cause = cause;
            _cutStartUtc = nowUtc;
            _tickFloorUtc = nowUtc;
            _gapStartUtc = gapStartUtc < nowUtc ? gapStartUtc : nowUtc;
            _linkBackUtc = null;
            _ordersWereDown = false;
            _anyDown = false;
            _linkReturned = false;
            _ordersBackUtc = null;
            _accountOk = false;
            _barsOk = false;
        }

        private void Count(DateTime nowEt)
        {
            TimeSpan t = nowEt.TimeOfDay;
            if (t >= SessionFilter.RthOpenEt && t <= _lastEntryEt) _cuts++;
        }
    }
}
