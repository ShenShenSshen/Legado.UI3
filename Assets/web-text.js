const WebText = (() => {
  const controls = [
    'script,style,template,noscript,iframe,svg,canvas,header,footer,nav,aside,form,button,input,select,textarea,h1',
    '[hidden],[inert],[aria-hidden="true"],[role="navigation"],[role="toolbar"],[role="status"],[role="dialog"],[role="complementary"]',
    '.toolbar,.reader-toolbar,.read-toolbar,.read-tools,.reader-tools,.font-controls,.font-settings,.font-panel,.font-size-control',
    '.chapter-nav,.chapter-nav-buttons,.pagination,.pager,.page-nav,.page-controls,.book-controls',
    '.ads,.advertisement,.recommendations,.recommend-list,.related-books,.comments,.comment-list'
  ].join(',');
  const nav = /^(?:上一章|下一章|上一回|下一回|上一页|下一页|上一頁|下一頁|返回目录|章节目录|加入书架|加入书签|目录|投票|章节报错|第?\s*[（(]?\d+\s*\/\s*\d+[)）]?\s*页)[\s›»→←<>]*$/;
  const preferences = /^(?:字体(?:大小|设置)?|字号|文字大小|背景(?:色|颜色)?|阅读设置|排版设置|行距)(?:[\s：:]+(?:宋体|黑体|楷体|微软雅黑|默认|特大|小|中|大|夜间|白天|[\d.]+(?:px|pt|em|%)?))*$/i;
  function ignore(element) {
    return element.matches(controls) || element.style?.display === 'none' ||
      /^(?:hidden|collapse)$/.test(element.style?.visibility || '') ||
      (element.style?.opacity !== '' && Number(element.style?.opacity) === 0);
  }
  function clean(paragraphs) {
    return paragraphs.map(text => text.replace(/\u00a0/g, ' ').trim()).filter(text => text &&
      !nav.test(text) && !preferences.test(text) &&
      !/^(?:本章未完.{0,25}(?:下一页|继续阅读)|请点击下一页继续|请收藏本站|最新网址\s*[:：]|本站域名\s*[:：]|(?:相关推荐|推荐阅读|猜你喜欢)\s*[:：])/.test(text));
  }
  function pageUrl(value, base) {
    if (!value) return '';
    try {
      const address = new URL(value, base);
      if (address.origin !== new URL(base).origin || address.username || address.password) return '';
      address.hash = '';
      return address.href;
    } catch { return ''; }
  }
  function pageLabel(node) {
    return (node.getAttribute('aria-label') || node.getAttribute('title') || node.textContent || '').replace(/[\s›»→←<>]+/g, '');
  }
  function nextPage(root, url) {
    const current = pageUrl(url, url);
    for (const link of root.querySelectorAll('a[href]')) {
      if (!/^(?:下一页|下一頁|下页|后一页|继续阅读下一页)$/i.test(pageLabel(link))) continue;
      const address = pageUrl(link.getAttribute('href'), url);
      if (address && address !== current) return address;
    }
    return '';
  }
  function chapterTitle(title) {
    return String(title || '').replace(/[（(]\s*\d+\s*\/\s*\d+\s*[)）]\s*页?|第\s*\d+\s*页\s*$/g, '').trim();
  }
  return { ignore, clean, pageUrl, pageLabel, nextPage, chapterTitle };
})();
