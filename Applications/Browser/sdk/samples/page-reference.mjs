export default {
  id: 'atomic.page-reference-js',
  name: 'Format page reference',
  description: 'Returns the current page title and site origin.',
  run({ title, origin }) {
    return `${title || origin}\n${origin}`;
  }
};
