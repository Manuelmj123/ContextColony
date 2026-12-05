from fastapi import FastAPI

from .routes import router

app = FastAPI(title="catalog-service", version="0.9.0")
app.include_router(router)


@app.get("/healthz")
def healthz():
    return {"status": "ok"}
