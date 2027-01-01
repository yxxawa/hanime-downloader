namespace Hanime1Downloader.CSharp.Models;

/// <summary>详情页可点击标签：Display 用于界面展示，Query 保留站点检索关键词。</summary>
public sealed record TagLink(string Display, string Query);
