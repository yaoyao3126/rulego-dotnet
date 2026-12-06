// Runtime settings. Empty baseURL means the server that delivered this page.
window.config = {
  baseURL: '',
  wsURL: (location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host,
};
