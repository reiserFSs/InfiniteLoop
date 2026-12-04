using Newtonsoft.Json;

namespace AscNet.SDKServer.Models
{
    public sealed class AuthRequest
    {
        [JsonProperty("username", NullValueHandling = NullValueHandling.Ignore)]
        public string? Username { get; set; }

        [JsonProperty("password", NullValueHandling = NullValueHandling.Ignore)]
        public string? Password { get; set; }

        [JsonProperty("token", NullValueHandling = NullValueHandling.Ignore)]
        public string? Token { get; set; }
    }
}
