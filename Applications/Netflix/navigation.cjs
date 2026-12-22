const home = 'https://www.netflix.com/browse';

function isNetflixPage(address) {
  try {
    const url = new URL(address);
    return url.protocol === 'https:' && !url.username && !url.password && !url.port &&
      (url.hostname === 'netflix.com' || url.hostname.endsWith('.netflix.com'));
  } catch {
    return false;
  }
}

module.exports = { home, isNetflixPage };
