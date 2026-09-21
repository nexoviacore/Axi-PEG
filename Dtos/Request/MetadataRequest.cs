namespace AxPeg.Dtos.Request
{
    public class MetadataRequest
    {
        public string AppName { get; set; } = string.Empty;
        public string UserName { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string ProcessName { get; set; } = string.Empty;
        public string TaskName { get; set; } = string.Empty;
        public string Seed { get; set; } = string.Empty;
        public string Trace { get; set; } = string.Empty;
    }
}
