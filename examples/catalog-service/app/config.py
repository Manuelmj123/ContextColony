from pydantic_settings import BaseSettings


class Settings(BaseSettings):
    database_url: str = "postgresql+psycopg://catalog:CHANGE_ME@catalog-db:5432/catalog"
    orders_api_url: str = "http://orders-api:8080"
    orders_api_timeout_seconds: float = 3.0


settings = Settings()
