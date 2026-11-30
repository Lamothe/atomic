export class ApiError extends Error {
  constructor(message: string, readonly status: number) {
    super(message);
    this.name = "ApiError";
  }
}

export const getApiUrl = (stub: string): string => `/api/${stub}`;

export const apiSend = async (
  method: string,
  stub: string,
  body?: unknown,
  signal?: AbortSignal,
): Promise<Response> => {
  signal?.throwIfAborted();
  const url = getApiUrl(stub);
  const res = await fetch(url, {
    method,
    headers: body === undefined ? undefined : { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
    signal,
  });

  if (!res.ok) {
    if (res.status === 429) {
      throw new Error("Locked out");
    }
    let detail = "";
    try {
      const errBody = await res.json();
      if (errBody && typeof errBody.error === "string") {
        detail = errBody.error;
      } else if (errBody?.errors && typeof errBody.errors === "object") {
        detail = Object.values(errBody.errors).flat().join(" ");
      } else if (errBody?.data && typeof errBody.data.error === "string") {
        detail = errBody.data.error;
      }
    } catch {
      // non-JSON or empty body
    }
    throw new ApiError(detail || `API Error: ${res.status} - ${res.statusText}`, res.status);
  }
  return res;
};

export const apiGet = async <T>(stub: string, signal?: AbortSignal): Promise<T> => {
  const res = await apiSend("GET", stub, undefined, signal);
  signal?.throwIfAborted();
  return res.status === 204 ? ({} as T) : res.json();
};

export const apiPost = async <T>(
  stub: string,
  body?: unknown,
  signal?: AbortSignal,
): Promise<T> => {
  const res = await apiSend("POST", stub, body, signal);
  return res.status === 204 ? ({} as T) : res.json();
};

export const apiPut = async <T>(
  stub: string,
  body?: unknown,
  signal?: AbortSignal,
): Promise<T> => {
  const res = await apiSend("PUT", stub, body, signal);
  return res.status === 204 ? ({} as T) : res.json();
};

export const apiDelete = async (stub: string): Promise<void> => {
  await apiSend("DELETE", stub);
};
