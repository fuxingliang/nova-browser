using System;

namespace Nova.Browser;

/// <summary>
/// 广告猎手：内置广告规则（域名黑名单 + URL 特征）。
/// 配合 WebView2 请求级拦截（WebResourceRequested）使用，命中规则 → 返回 204 空响应，
/// 广告资源加载失败即不显示。规则按"后缀匹配"，凡 host 等于或以 .suffix 结尾即命中。
/// 覆盖国际主流广告联盟/SSP/DSP 与国内广告联盟；页面内已渲染的广告元素由
/// AdHideScript（CSS 元素隐藏）兜底。
/// </summary>
public static class AdBlock
{
    /// <summary>广告 / 追踪域名（含子域，host 等于或以其为后缀即命中）。</summary>
    private static readonly string[] BlockedHostSuffixes =
    [
        // ==================== 国际广告联盟 / DSP / SSP / 广告交易 ====================
        // Google 系
        "doubleclick.net", "googlesyndication.com", "googleadservices.com",
        "googletagservices.com", "adservice.google.com", "adservice.google.cn",
        // 主流广告网络
        "adnxs.com", "appnexus.com", "criteo.net", "criteo.com",
        "taboola.com", "outbrain.com", "rubiconproject.com", "moatads.com",
        "openx.net", "pubmatic.com", "adform.net", "bidswitch.net",
        "casalemedia.com", "adsrvr.org", "adroll.com", "amazon-adsystem.com",
        "adtechus.com", "eyeota.net", "mathtag.com", "media.net",
        "mgid.com", "nativeroll.tv", "onetag.com", "revcontent.com",
        "sharethrough.com", "spotxchange.com", "teads.tv", "triplelift.com",
        "yieldmo.com", "zdbb.net", "zedo.com", "advertising.com",
        "adsafeprotected.com", "bluekai.com", "demdex.net", "krxd.net",
        "lijit.com", "quantserve.com", "scorecardresearch.com", "tapad.com",
        "tidaltv.com", "yieldlab.net", "adgeneration.net", "adlantis.jp",
        "content.ad", "propellerads.com", "popads.net", "adsterra.com",
        // 更多国际 DSP/SSP
        "adswizz.com", "adtelligent.com", "adtheorent.com", "adglare.net",
        "adkmob.com", "admob.com", "adriver.ru", "adsafemedia.com",
        "adscale.de", "adtilt.com", "brightroll.com", "buysellads.com",
        "chartboost.com", "clickadu.com", "clicksor.com", "connectad.io",
        "contextweb.com", "conversantmedia.com", "dianomi.com", "districtm.io",
        "emxdgt.com", "exponential.com", "freewheel.tv", "gumgum.com",
        "imonomy.com", "indexexchange.com", "inmobi.com", "jivox.com",
        "kargo.com", "lkqd.net", "loopme.com", "mediamath.com",
        "mediavine.com", "mobfox.com", "mojiva.com", "nativo.com",
        "nend.net", "pixfuture.com", "playwire.com", "plista.com",
        "pulsepoint.com", "quantcast.com", "radiumone.com", "rhythmone.com",
        "richaudience.com", "rtbhub.com", "shareasale.com", "simpli.fi",
        "smaato.com", "smartadserver.com", "smartclip.net", "spot.im",
        "stailamedia.com", "tremorhub.com", "ucfunnel.com", "underdogmedia.com",
        "undertone.com", "valueclick.com", "venatusmedia.com", "videologygroup.com",
        "vidoomy.com", "xaxis.com", "yieldbot.com", "yieldone.com",
        "zergnet.com", "z5x.net", "rtbhouse.com", "improvedigital.com",
        "unrulymedia.com", "yandexads.com", "r2b2.cz", "adskeeper.com",

        // ==================== 国内广告联盟 / 广告网络 ====================
        // 百度联盟
        "pos.baidu.com", "cpro.baidu.com", "nsclick.baidu.com",
        "dlswbr.baidu.com", "spcode.baidu.com",
        // 360 广告联盟
        "union.360.cn",
        // 阿里妈妈 / 淘宝联盟
        "tanx.com", "alimama.com", "ad.3.cn",
        // 腾讯广点通 / 广告
        "gdt.qq.com", "rqd.qq.com", "mct.qq.com", "ad.qq.com",
        // 视频 / 门户广告子域
        "ad.youku.com", "adapi.youku.com", "ad.iqiyi.com", "ad.xiaomi.com",
        "ad.csdn.net",
    ];

    /// <summary>URL 路径中的高置信广告特征（刻意保守，避免误伤正常内容）。</summary>
    private static readonly string[] UrlFeatures =
    [
        "/adframe", "/adserver", "/adclick", "/advert", "/adsspace", "/ads/",
    ];

    /// <summary>判断 URL 是否命中广告规则。</summary>
    public static bool IsBlocked(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;

        // 域名黑名单：精确匹配或子域后缀匹配
        var host = uri.Host; // Uri.Host 已小写、不含端口
        foreach (var suffix in BlockedHostSuffixes)
        {
            if (host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal)) return true;
        }

        // 路径特征
        var path = uri.AbsolutePath;
        foreach (var feature in UrlFeatures)
        {
            if (path.Contains(feature, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }
}
