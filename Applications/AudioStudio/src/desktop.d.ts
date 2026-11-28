interface Window {
  audioStudio: {
    onCloseRequest: (close: () => Promise<boolean>) => () => void;
  };
}
