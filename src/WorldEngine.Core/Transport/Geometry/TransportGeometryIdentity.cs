using System;
using System.Security.Cryptography;
using System.Text;

namespace WorldEngine.Core.Transport.Geometry
{
    public static class TransportGeometryIdentity
    {
        public static string Sha256(string canonicalText)
        {
            if (canonicalText == null) throw new ArgumentNullException(nameof(canonicalText));
            byte[] bytes = new UTF8Encoding(false, true).GetBytes(canonicalText);
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                StringBuilder b = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) b.Append(hash[i].ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
                return b.ToString();
            }
        }
    }
}
