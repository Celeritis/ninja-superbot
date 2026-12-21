using System;
using System.IO;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    /// <summary>Directorio temporal que se borra al final del test.</summary>
    internal sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "superbot-bus-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; private set; }

        public string File(string name)
        {
            return System.IO.Path.Combine(Path, name);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, true);
            }
            catch (IOException)
            {
            }
        }
    }

    internal static class RepoPaths
    {
        /// <summary>Ruta a bus_schema/examples/&lt;mensaje&gt;/&lt;archivo&gt; buscando la raíz del repo hacia arriba.</summary>
        public static string Example(string message, string file)
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            while (dir != null)
            {
                string candidate = Path.Combine(dir, "bus_schema", "examples", message, file);
                if (File.Exists(candidate))
                    return candidate;
                dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
            throw new FileNotFoundException("No se encontró bus_schema/examples/" + message + "/" + file);
        }
    }
}
