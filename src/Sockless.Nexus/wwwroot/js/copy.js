// A button with data-copy="id" copies the text of that element, and says for a moment that it did.
(() => {
  // Browsers only have the clipboard over HTTPS and on localhost. Elsewhere the selected text is copied, and it stays selected, so
  // when that fails too, the keyboard still works.
  const copy = async source => {
    try {
      await navigator.clipboard.writeText(source.textContent);
      return true;
    } catch {
      getSelection().selectAllChildren(source);
      return document.execCommand('copy');
    }
  };

  document.addEventListener('click', async event => {
    const button = event.target.closest?.('[data-copy]');
    if (!button) return;
    const label = button.querySelector('span');
    const copied = await copy(document.getElementById(button.dataset.copy));
    label.textContent = copied ? 'Copied' : 'Press Ctrl+C';
    clearTimeout(button.copyTimer);
    button.copyTimer = setTimeout(() => { label.textContent = 'Copy'; }, copied ? 2000 : 6000);
  });
})();
