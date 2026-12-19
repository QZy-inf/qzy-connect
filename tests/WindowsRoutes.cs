using System;
using System.Linq;
using System.Text;

namespace QZyRoute
{
    internal static class WindowsRoutes
    {
        private static int Main()
        {
            string vless = "vless://12345678-1234-1234-1234-123456789012@one.example.invalid:443?security=tls&type=ws&path=%2Fa#First";
            string hy = "hysteria2://example-password@two.example.invalid:443#Second";
            string trojan = "trojan://example-password@three.example.invalid:443?security=tls#Third";
            var routes = Profiles.Parse(Convert.ToBase64String(Encoding.UTF8.GetBytes(
                String.Join("\n", new[] {vless,hy,trojan,vless}))));
            if (routes.Count != 3 || !routes.Select(p=>p.Protocol).SequenceEqual(new[]{"VLESS","Hysteria2","Trojan"}))
                throw new Exception("Import failed");
            if (Profiles.Parse(vless.Replace("security=tls","security=none")).Count != 0)
                throw new Exception("Rejected transport was accepted");
            if (Profiles.Parse("{\"outbounds\":[{\"protocol\":\"socks\",\"settings\":{\"servers\":[{\"address\":\"proxy.example.invalid\",\"port\":1080}]}}]}").Count != 1)
                throw new Exception("Xray JSON import failed");
            foreach (var route in routes)
                if (!Tunnel.Validate(Profiles.BuildConfig(route,"Ethernet",19276)))
                    throw new Exception("Xray declined " + route.Protocol);
            Console.WriteLine("Windows: three links, Base64, deduplication, JSON, Xray validation passed.");
            return 0;
        }
    }
}
