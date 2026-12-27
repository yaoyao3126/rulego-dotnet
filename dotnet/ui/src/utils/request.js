import axios from 'axios';
import { SESSIONSTORAGE_KEYS, getSession } from '@src/utils/sessionstorage';
import { ElMessage } from 'element-plus';

export const baseURL = window.config.baseURL + '/api/v1';

export const request = axios.create({
  baseURL,
  timeout: 1000 * 5,
});

export const rawRequest = axios.create({
  baseURL,
  timeout: 1000 * 5,
});

/** Adds the login token, unless the caller set an Authorization header itself. */
function withToken(config) {
  const token = getSession(SESSIONSTORAGE_KEYS.TOKEN);
  if (token) {
    config.headers.set('Authorization', `Bearer ${token}`, false);
  }
  return config;
}

request.interceptors.request.use(withToken);
rawRequest.interceptors.request.use(withToken);

request.interceptors.response.use(
  (response) => {
    return response.data;
  },
  (error) => {
    if (error.response) {
      const { status, data } = error.response;
      ElMessage.error(`Error ${status}: ${data.message || JSON.stringify(data)}`);
    } else {
      ElMessage.error(`Error: ${error.message}`);
    }
    return Promise.reject(error);
  },
);
