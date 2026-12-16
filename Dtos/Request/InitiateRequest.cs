namespace AxPeg.Dtos.Request
{
    public class InitiateRequest
    {
        /// <summary>The AxAuth ARM session; the application is its APPNAME, as in ARM's AxPut.</summary>
        [System.Text.Json.Serialization.JsonPropertyName("ARMSessionId")]
        public string? ARMSessionId { get; set; }
        public string ProcessName { get; set; } = string.Empty;
        public string TaskName { get; set; } = string.Empty;
        public string IndexNo { get; set; } = string.Empty;
        public string KeyValue { get; set; } = string.Empty;
    }
}
