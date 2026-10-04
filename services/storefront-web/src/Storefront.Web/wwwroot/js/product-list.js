// Product list (Home/Index): paging and the category filter over GET /api/products, and
// "add to cart" over POST /api/cart/items. Prices shown here are for display only: the cart and
// checkout re-read them on the server.
(function () {
  'use strict';
  const api = window.storeApi;

  Vue.createApp({
    data() {
      return {
        categories: [],
        category: new URLSearchParams(window.location.search).get('category') || '',
        products: [],
        quantities: {},
        page: 1,
        totalPages: 0,
        loading: true,
        adding: null,
        error: '',
        notice: '',
      };
    },
    async mounted() {
      try {
        this.categories = await api.get('/api/products/categories');
      } catch (e) {
        this.error = e.title;
      }
      const page = parseInt(new URLSearchParams(window.location.search).get('page') || '1', 10);
      await this.load(Number.isFinite(page) ? page : 1);
    },
    methods: {
      money: api.money,
      async load(page) {
        this.loading = true;
        this.error = '';
        try {
          const query = new URLSearchParams({ page: String(page) });
          if (this.category) {
            query.set('category', this.category);
          }
          const result = await api.get('/api/products?' + query.toString());
          this.products = result.items;
          this.page = result.page;
          this.totalPages = result.totalPages;
          for (const p of result.items) {
            if (!this.quantities[p.id]) {
              this.quantities[p.id] = 1;
            }
          }
          // Keep the page and filter in the address bar, so reload and back work.
          window.history.replaceState(null, '', '/?' + query.toString());
        } catch (e) {
          this.error = e.title;
          this.products = [];
        } finally {
          this.loading = false;
        }
      },
      async add(product) {
        this.adding = product.id;
        this.error = '';
        this.notice = '';
        try {
          const quantity = this.quantities[product.id] || 1;
          await api.post('/api/cart/items', { productId: product.id, quantity });
          this.notice = 'Added ' + quantity + ' x ' + product.name + ' to your cart.';
        } catch (e) {
          const fieldMessage = Object.values(e.fieldErrors || {}).flat()[0];
          this.error = fieldMessage || e.title;
        } finally {
          this.adding = null;
        }
      },
    },
  }).mount('#product-list');
})();
