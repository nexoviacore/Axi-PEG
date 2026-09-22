namespace AxPeg.Dtos.Request
{
    public class SkipRequest
    {
        public string AppName { get; set; } = string.Empty;
        public string ProcessName { get; set; } = string.Empty;
        public string TaskName { get; set; } = string.Empty;
        public string TransId { get; set; } = string.Empty;
        public string CurrentIndex { get; set; } = string.Empty;
    }
}
