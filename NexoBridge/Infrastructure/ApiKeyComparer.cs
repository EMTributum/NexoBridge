using System;
using System.Security.Cryptography;
using System.Text;

namespace NexoBridge.Infrastructure
{
    /// <summary>Porównanie klucza API z nagłówka ze skonfigurowanym - stałoczasowe (na bajtach UTF-8), żeby czas odpowiedzi
    /// nie zdradzał, ile początkowych znaków klucza się zgadza. Wynik jest taki sam jak dla zwykłego porównania ordinalnego.</summary>
    public static class ApiKeyComparer
    {
        public static bool AreEqual(string provided, string expected)
        {
            if (provided == null || expected == null)
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(expected));
        }
    }
}
