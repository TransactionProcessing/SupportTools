window.logSearchDownload = (bytes) => {
    const url = URL.createObjectURL(new Blob([bytes], { type: "application/x-ndjson" }));
    const link = document.createElement("a");
    link.href = url;
    link.download = "logs.ndjson";
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
};
