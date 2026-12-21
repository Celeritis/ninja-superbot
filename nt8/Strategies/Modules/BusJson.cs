// Módulo puro (sin NinjaTrader.*). Parser JSON estricto (RFC 8259) para los archivos RPA → NT del bus.
// Sin dependencias externas: NT8 compila el .cs suelto y no garantizamos la misma DLL de JSON en NT8 y en tests.
// Sintaxis C# 7.3 (lo que compila NT8).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>
    /// Representación: objeto ⇒ <see cref="Dictionary{TKey,TValue}"/> (string, object) con comparación ordinal;
    /// arreglo ⇒ <see cref="List{T}"/> de object; string; número ⇒ <see cref="BusJson.Number"/>; bool; null ⇒ null.
    /// Rechaza claves duplicadas, BOM, comentarios, comas finales, NaN/Infinity y anidamiento &gt; 32.
    /// </summary>
    internal static class BusJson
    {
        internal const int MaxDepth = 32;

        /// <summary>Número JSON: valor double y si el literal era entero (sin fracción ni exponente).</summary>
        internal sealed class Number
        {
            internal Number(double value, bool isInteger)
            {
                Value = value;
                IsInteger = isInteger;
            }

            internal double Value { get; private set; }
            internal bool IsInteger { get; private set; }
        }

        internal static bool TryParse(string text, out object value, out string error)
        {
            value = null;
            if (text == null)
                return Fail("JSON vacío.", out error);
            if (text.Length > 0 && text[0] == '\uFEFF')
                return Fail("JSON con BOM.", out error);

            var p = new Parser(text);
            try
            {
                p.SkipWs();
                value = p.ReadValue(0);
                p.SkipWs();
                if (!p.AtEnd)
                    throw p.Error("contenido extra después del valor");
            }
            catch (FormatException ex)
            {
                value = null;
                return Fail(ex.Message, out error);
            }
            error = null;
            return true;
        }

        /// <summary>
        /// Lee un archivo pequeño del bus como UTF-8 estricto. <paramref name="ioRetries"/> reintentos ante
        /// <see cref="IOException"/> de archivo en uso (colisión con el rename del productor), cada <paramref name="retryDelayMs"/>.
        /// Devuelve false con <paramref name="notFound"/> = true solo si el archivo no existe y su directorio sí.
        /// Los mensajes de error no incluyen rutas.
        /// </summary>
        internal static bool TryReadSmallFile(string path, string label, int maxBytes, int ioRetries, int retryDelayMs,
                                              out string text, out bool notFound, out string error)
        {
            text = null;
            notFound = false;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    byte[] bytes;
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        if (fs.Length > maxBytes)
                            return Fail(label + ": supera " + maxBytes.ToString(CultureInfo.InvariantCulture) + " bytes.", out error);
                        bytes = new byte[fs.Length];
                        int read = 0;
                        while (read < bytes.Length)
                        {
                            int n = fs.Read(bytes, read, bytes.Length - read);
                            if (n == 0) break;
                            read += n;
                        }
                        if (read != bytes.Length)
                            return Fail(label + ": lectura incompleta.", out error);
                    }
                    if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                        return Fail(label + ": UTF-8 con BOM.", out error);
                    try
                    {
                        text = new UTF8Encoding(false, true).GetString(bytes);
                    }
                    catch (DecoderFallbackException)
                    {
                        return Fail(label + ": no es UTF-8 válido.", out error);
                    }
                    error = null;
                    return true;
                }
                catch (FileNotFoundException)
                {
                    notFound = true;
                    return Fail(label + ": no existe.", out error);
                }
                catch (DirectoryNotFoundException)
                {
                    // El directorio del bus lo crea el RPA: si falta, es un error de configuración, no un archivo ausente.
                    return Fail(label + ": el directorio del bus no existe.", out error);
                }
                catch (UnauthorizedAccessException)
                {
                    return Fail(label + ": sin permiso de lectura.", out error);
                }
                catch (IOException)
                {
                    if (attempt >= ioRetries)
                        return Fail(label + ": ilegible (archivo en uso).", out error);
                    if (retryDelayMs > 0)
                        Thread.Sleep(retryDelayMs);
                }
            }
        }

        private static bool Fail(string message, out string error)
        {
            error = message;
            return false;
        }

        private sealed class Parser
        {
            private readonly string _s;
            private int _i;

            internal Parser(string s)
            {
                _s = s;
            }

            internal bool AtEnd
            {
                get { return _i >= _s.Length; }
            }

            internal FormatException Error(string what)
            {
                return new FormatException("JSON inválido en posición " + _i.ToString(CultureInfo.InvariantCulture) + ": " + what + ".");
            }

            internal void SkipWs()
            {
                while (_i < _s.Length)
                {
                    char c = _s[_i];
                    if (c == ' ' || c == '\t' || c == '\n' || c == '\r') _i++;
                    else break;
                }
            }

            internal object ReadValue(int depth)
            {
                if (depth > MaxDepth) throw Error("anidamiento excesivo");
                if (AtEnd) throw Error("fin inesperado");
                char c = _s[_i];
                switch (c)
                {
                    case '{': return ReadObject(depth + 1);
                    case '[': return ReadArray(depth + 1);
                    case '"': return ReadString();
                    case 't': Expect("true"); return true;
                    case 'f': Expect("false"); return false;
                    case 'n': Expect("null"); return null;
                    default:
                        if (c == '-' || (c >= '0' && c <= '9')) return ReadNumber();
                        throw Error("valor inesperado");
                }
            }

            private void Expect(string literal)
            {
                if (string.CompareOrdinal(_s, _i, literal, 0, literal.Length) != 0)
                    throw Error("literal inválido");
                _i += literal.Length;
            }

            private Dictionary<string, object> ReadObject(int depth)
            {
                var obj = new Dictionary<string, object>(StringComparer.Ordinal);
                _i++; // {
                SkipWs();
                if (!AtEnd && _s[_i] == '}')
                {
                    _i++;
                    return obj;
                }
                while (true)
                {
                    SkipWs();
                    if (AtEnd || _s[_i] != '"') throw Error("se esperaba una clave");
                    string key = ReadString();
                    if (obj.ContainsKey(key)) throw Error("clave duplicada '" + key + "'");
                    SkipWs();
                    if (AtEnd || _s[_i] != ':') throw Error("se esperaba ':'");
                    _i++;
                    SkipWs();
                    obj[key] = ReadValue(depth);
                    SkipWs();
                    if (AtEnd) throw Error("objeto sin cerrar");
                    if (_s[_i] == ',') { _i++; continue; }
                    if (_s[_i] == '}') { _i++; return obj; }
                    throw Error("se esperaba ',' o '}'");
                }
            }

            private List<object> ReadArray(int depth)
            {
                var list = new List<object>();
                _i++; // [
                SkipWs();
                if (!AtEnd && _s[_i] == ']')
                {
                    _i++;
                    return list;
                }
                while (true)
                {
                    SkipWs();
                    list.Add(ReadValue(depth));
                    SkipWs();
                    if (AtEnd) throw Error("arreglo sin cerrar");
                    if (_s[_i] == ',') { _i++; continue; }
                    if (_s[_i] == ']') { _i++; return list; }
                    throw Error("se esperaba ',' o ']'");
                }
            }

            private string ReadString()
            {
                _i++; // "
                var sb = new StringBuilder();
                while (true)
                {
                    if (AtEnd) throw Error("cadena sin cerrar");
                    char c = _s[_i++];
                    if (c == '"') return CheckSurrogates(sb.ToString());
                    if (c < 0x20) throw Error("carácter de control en cadena");
                    if (c != '\\')
                    {
                        sb.Append(c);
                        continue;
                    }
                    if (AtEnd) throw Error("escape incompleto");
                    char e = _s[_i++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (_i + 4 > _s.Length) throw Error("escape \\u incompleto");
                            int code;
                            if (!int.TryParse(_s.Substring(_i, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code))
                                throw Error("escape \\u inválido");
                            _i += 4;
                            sb.Append((char)code);
                            break;
                        default:
                            throw Error("escape inválido");
                    }
                }
            }

            private string CheckSurrogates(string s)
            {
                for (int k = 0; k < s.Length; k++)
                {
                    if (char.IsHighSurrogate(s[k]))
                    {
                        if (k + 1 >= s.Length || !char.IsLowSurrogate(s[k + 1])) throw Error("surrogate UTF-16 suelto");
                        k++;
                    }
                    else if (char.IsLowSurrogate(s[k]))
                    {
                        throw Error("surrogate UTF-16 suelto");
                    }
                }
                return s;
            }

            private Number ReadNumber()
            {
                int start = _i;
                bool isInteger = true;
                if (_s[_i] == '-') _i++;
                if (AtEnd) throw Error("número incompleto");
                if (_s[_i] == '0')
                {
                    _i++;
                }
                else if (_s[_i] >= '1' && _s[_i] <= '9')
                {
                    while (!AtEnd && _s[_i] >= '0' && _s[_i] <= '9') _i++;
                }
                else
                {
                    throw Error("número inválido");
                }
                if (!AtEnd && _s[_i] == '.')
                {
                    isInteger = false;
                    _i++;
                    if (AtEnd || _s[_i] < '0' || _s[_i] > '9') throw Error("número inválido");
                    while (!AtEnd && _s[_i] >= '0' && _s[_i] <= '9') _i++;
                }
                if (!AtEnd && (_s[_i] == 'e' || _s[_i] == 'E'))
                {
                    isInteger = false;
                    _i++;
                    if (!AtEnd && (_s[_i] == '+' || _s[_i] == '-')) _i++;
                    if (AtEnd || _s[_i] < '0' || _s[_i] > '9') throw Error("número inválido");
                    while (!AtEnd && _s[_i] >= '0' && _s[_i] <= '9') _i++;
                }
                double v;
                if (!double.TryParse(_s.Substring(start, _i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ||
                    double.IsInfinity(v) || double.IsNaN(v))
                    throw Error("número fuera de rango");
                return new Number(v, isInteger);
            }
        }
    }
}
