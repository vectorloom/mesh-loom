// The one way the page apps call the Storefront's own /api endpoints. Same-origin only: the
// browser never sees a downstream URL, token or key. Every state-changing call carries the
// antiforgery token from the layout's <meta name="csrf-token">.
//
// A failed call rejects with a StoreApiError holding the BFF's ProblemDetails, already in
// friendly words: `title` for a banner, `fieldErrors` ({ "shipping.address": ["..."] }) for forms,
// and `problem`, the whole ProblemDetails, for a page that acts on its `type` and extra members.
(function () {
  'use strict';

  class StoreApiError extends Error {
    constructor(status, title, fieldErrors, problem) {
      super(title);
      this.status = status;
      this.title = title;
      this.fieldErrors = fieldErrors || {};
      this.problem = problem || {};
    }
  }

  function csrfToken() {
    const meta = document.querySelector('meta[name="csrf-token"]');
    return meta ? meta.getAttribute('content') : '';
  }

  async function request(method, url, body) {
    const headers = { Accept: 'application/json' };
    if (method !== 'GET') {
      headers['X-CSRF-TOKEN'] = csrfToken();
    }
    if (body !== undefined) {
      headers['Content-Type'] = 'application/json';
    }

    let response;
    try {
      response = await fetch(url, {
        method,
        headers,
        credentials: 'same-origin',
        body: body === undefined ? undefined : JSON.stringify(body),
      });
    } catch (e) {
      throw new StoreApiError(0, 'We couldn\'t reach the store. Check your connection and try again.');
    }

    if (response.status === 401) {
      // Signed out (or the session ended): go sign in, then come back here.
      window.location.href = '/Account/Login?returnUrl=' + encodeURIComponent(window.location.pathname + window.location.search);
      throw new StoreApiError(401, 'Please sign in to continue.');
    }

    const text = await response.text();
    let json = null;
    if (text) {
      try {
        json = JSON.parse(text);
      } catch (e) {
        json = null;
      }
    }

    if (!response.ok) {
      const title = json && json.title ? json.title : 'Something went wrong. Please try again.';
      throw new StoreApiError(response.status, title, json && json.errors, json);
    }

    return json;
  }

  function money(amount) {
    return new Intl.NumberFormat('en-US', { style: 'currency', currency: 'USD' }).format(amount);
  }

  window.storeApi = {
    get: (url) => request('GET', url),
    post: (url, body) => request('POST', url, body === undefined ? {} : body),
    put: (url, body) => request('PUT', url, body),
    del: (url) => request('DELETE', url),
    money,
    StoreApiError,
  };
})();
