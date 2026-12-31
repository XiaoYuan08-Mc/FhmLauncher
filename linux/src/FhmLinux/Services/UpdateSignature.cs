using System.Security.Cryptography;
using System.Text;

namespace FhmLinux.Services;

/// <summary>
/// 启动器更新清单验签。公钥与 Windows 内置的两把完全一致；
/// 私钥只在 API 服务器上，服务端对 `version\nurl\nsha256` 做 RSASSA-PKCS1-v1_5 + SHA-256。
/// </summary>
public static class UpdateSignature
{
    private static readonly string[] PublicKeys =
    [
        """
-----BEGIN PUBLIC KEY-----
MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAnXX0aM8zXf0kfNu/S+7r
l/Ct048BC7ETAUE1hbYVxP4h8Zqg9nC/25N4c+NIxII/u5E8MMgZZkpNy+ekqgDC
tO8Cgs5ZOyUKSu1DbrfWEQEI/DRALwFcHUkt8kKIQT7RwK2hMyvzJpTVWZ9Bnnur
qubwWBM4lDhnq/JmQrkQYn+GKAGbdkBK71KEkxJ1U7ede7K1KpbnX9yxXlmbfvU4
G6UYD2dmZkdICkCwJoX9ha3P+ByMQ3kiU//8jKVvf2hibWp2m7dN0jv5vm/b6a8Y
9W4iuPnW6VWlYDTaj3vo9/2pdIylta08gOlPLGlaRnsGYCxJ0UhQxLIWVt/zQW0I
rweNW+KsRaAOXk0/V9ndn1ybC8RM8ysIT7AX4dDjpT4lssRqxpFo9mddco9ECMGd
7otA7Hor1ds+aqg+l7YdDszOZ79vLrKA2QfKrE+35I/Q7JUtRjFK4eobRD+LS5WJ
hqHmTSIrs4DXTXqByYUF8lmjLuZWGe+2VRV/vw3u0Fc5AgMBAAE=
-----END PUBLIC KEY-----
""",
        """
-----BEGIN PUBLIC KEY-----
MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAx9xwM3D0Zl/xYc6RL+xz
tIccxbJsAHPOydaKwlstxoWwzrifKqrcbtUpQW5qW5YGcxB+9ljuimoGpTXvDc5U
SfehAGrX+T67RGqCdGBj+jGIf9O4BZqko+STmqtsPJ0T74d7fXy/vEqHSsv9lXdn
VF2gBBwMvhkpAPT/L7ssKluUa7seiCrxPcx2xLkn7Yy5y7E/5FJVHjEFoZ1zaNcO
pYYHi4u5I6Vk5F6TrL+qiKg7PYImLzQARSI866n7BZXkL9jISWmAclx9OjFD9mfR
0A8yAQDqG+712ygZaRfo6ZMR0EzX7ZZlFljgMaMlm5A/12ObiB+eOCYgoG6VgPPn
NIVfefofOO8TXxb02OX0Ypn7+gLQ4igJjvfjpHi9JOvd3B1fzcAiqQ9arodJ0lwf
CVsvX7o9l5OJdZh4wAAm6TSvz6Dt40711jWuxuL2YnltCeT0PPa8WHUpiHPe2Gg2
LQXdJ7qFN18/iEfFvAv96LVYAtqVXeRkV4TlAWKhkRUxAgMBAAE=
-----END PUBLIC KEY-----
""",
    ];

    public static bool Verify(string version, string url, string sha256, string signature)
    {
        if (string.IsNullOrWhiteSpace(signature)) return false;
        byte[] sig;
        try { sig = Convert.FromBase64String(signature.Trim()); }
        catch { return false; }
        var manifest = $"{version.Trim()}\n{url.Trim()}\n{sha256.Trim().ToLowerInvariant()}";
        var data = Encoding.UTF8.GetBytes(manifest);
        foreach (var pem in PublicKeys)
        {
            try
            {
                using var rsa = RSA.Create();
                rsa.ImportFromPem(pem);
                if (rsa.VerifyData(data, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                    return true;
            }
            catch { /* 某一把公钥异常不影响另一把 */ }
        }
        return false;
    }
}
