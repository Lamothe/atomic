function configureSiteUserAgents(webRequest) {
  // BOM rejects the Electron product token even on a normal browser navigation.
  // Keep Chromium's actual version and leave other sites' requests unchanged.
  const filter = { urls: ['https://bom.gov.au/*', 'https://www.bom.gov.au/*'] };
  webRequest.onBeforeSendHeaders(filter, ({ requestHeaders }, callback) => {
    const key = Object.keys(requestHeaders).find(name => name.toLowerCase() === 'user-agent');
    if (!key) return callback({});
    const agent = requestHeaders[key];
    const compatibleAgent = agent.replace(/ Electron\/[^ ]+(?= |$)/, '');
    if (compatibleAgent === agent) return callback({});
    callback({ requestHeaders: { ...requestHeaders, [key]: compatibleAgent } });
  });
}

module.exports = { configureSiteUserAgents };
