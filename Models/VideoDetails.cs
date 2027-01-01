namespace Hanime1Downloader.CSharp.Models;

public sealed class VideoDetails
{
    public required string VideoId { get; init; }
    public required string Title { get; init; }
    public required string Url { get; init; }
    public string CoverUrl { get; set; } = string.Empty;
    public string UploadDate { get; set; } = string.Empty;
    public string Views { get; set; } = string.Empty;
    public string Likes { get; set; } = string.Empty;
    public string Duration { get; set; } = string.Empty;
    /// <summary>站点作者名；仅标题带 [作者] 前缀时回退使用标题推导值。</summary>
    public string AuthorName { get; set; } = string.Empty;
    /// <summary>用于站点作者检索的原始作者词，保留繁体/日文原字，展示时再按需简体化。</summary>
    public string AuthorQueryName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = [];
    public List<VideoSummary> RelatedVideos { get; set; } = [];
    public List<VideoSource> Sources { get; set; } = [];
    public VideoDetailsLoadOptions LoadOptions { get; set; } = VideoDetailsLoadOptions.Basic;
}
